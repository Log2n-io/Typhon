// TERRA web unit tests (vitest, Node): the logic that does not need a browser. Added by the pre-M3 review.

import { readFileSync } from 'node:fs';
import { NullEngine, Scene, Texture, Vector3 } from '@babylonjs/core';
import { packTint } from '@mmorpg/rendr';
import { describe, expect, it } from 'vitest';
import { type ChunkData, decodeChunk, getBit } from '../src/bundle/chunk-codec';
import { clampField, getPath, mergeParams, setPath } from '../src/editor/panel';
import { decodeState, diffParams, encodeState } from '../src/editor/url-state';
import { cellHeight, chooseFlip } from '../src/render/cell-triangles';
import { buildTerrainArrays } from '../src/dev/reference-mesh';
import { buildPatchPositions, packCellFlags } from '../src/render/patch-layout';
import { downsample, fullTile, NO_SHORE, NOT_DRAWN } from '../src/render/patch-tile';
import { CLASS_NAMES, packProps, PROP_STRIDE, selectLevels } from '../src/render/prop-layer-stride';
import { buildFootprintField, buildRoadField, ROAD_RES_M, roadEdgeDistance, sampleRoadEdge } from '../src/render/road-layer';
import { rampAt, SKY_FOG_GLSL, sunDirection } from '../src/render/sky';
import { DEFINITIONS, MAIN, WATER_DEFINITIONS, WATER_FRAGMENT_DEFINITIONS, WATER_FRAGMENT_MAIN, WATER_MAIN } from '../src/render/terrain-patch';
import { candidate, clump, GRID_M, grassTint, SURFACE_CLUMP, SURFACE_DENSITY, SURFACE_HEIGHT_M } from '../src/render/grass-layer';
import { bakeUvArray, TINT_MAX } from '../src/render/kit-draw';
import { derivePoolShaders, fitsPool } from '../src/render/impostor-pool';
import { ShaderStore } from '@babylonjs/core';
import '@mmorpg/asset/babylon';
import { patchSurfaceHeight, patchVertex } from './patch-twin';
import { distToChunk, sampleGround } from '../src/stream/streamer';
import { buildWaterPositions } from '../src/dev/reference-mesh';

const golden = (name: string) => new URL(`./golden/${name}`, import.meta.url);

describe('chunk codec: C# ↔ TS parity', () => {
  it('decodes the committed golden chunk exactly as the C# encoder wrote it', () => {
    const bin = readFileSync(golden('chunk-c8.bin'));
    const want = JSON.parse(readFileSync(golden('chunk-c8.json'), 'utf8'));
    const c = decodeChunk(bin.buffer.slice(bin.byteOffset, bin.byteOffset + bin.byteLength));
    const b64 = (s: string) => Array.from(Buffer.from(s, 'base64'));
    expect([c.cx, c.cz, c.originX, c.originY, c.originZ, c.spacing, c.cells]).toEqual([want.cx, want.cz, want.originX, want.originY, want.originZ, want.spacing, want.cells]);
    expect(Array.from(c.heights)).toEqual(want.heights);
    expect(Array.from(c.diagonal)).toEqual(b64(want.diagonal));
    expect(Array.from(c.holes)).toEqual(b64(want.holes));
    expect(Array.from(c.surface)).toEqual(b64(want.surface));
    expect(Array.from(c.ground)).toEqual(want.ground);
    expect(Array.from(c.ao)).toEqual(b64(want.ao));
    expect(Array.from(c.horizon)).toEqual(b64(want.horizon));
    expect(Array.from(c.water!)).toEqual(want.water);
    expect(Array.from(c.wet!)).toEqual(b64(want.wet));
    expect(Array.from(c.assets)).toEqual(want.assets);
    expect(c.instances).toEqual(want.instances);
  });

  it('the client knows every instance class C# can emit (one per-class table entry each)', () => {
    const want = JSON.parse(readFileSync(golden('chunk-c8.json'), 'utf8'));
    expect(CLASS_NAMES.length).toBe(want.classes);
  });
});

describe('packProps: instances grouped by class', () => {
  const inst = (flags: number, x: number) => ({ x, y: 0, z: 0, yaw: 0, scale: 4096, flags, keepRank: 0, asset: 0 });
  it('groups by class, keeps the order inside a class, and drops unknown classes', () => {
    const { props, classStart, dropped } = packProps([inst(3, 1), inst(0, 2), inst(15, 9), inst(3, 3), inst(11, 4), inst(0, 5)]);
    expect(dropped).toBe(1); // class 15: not in CLASS_NAMES
    expect(classStart.length).toBe(CLASS_NAMES.length + 1);
    expect(Array.from(classStart.slice(0, 5))).toEqual([0, 2, 2, 2, 4]);
    expect(classStart[CLASS_NAMES.length]).toBe(5);
    const xs = Array.from({ length: 5 }, (_, k) => props[k * PROP_STRIDE]);
    expect(xs).toEqual([2, 5, 1, 3, 4]);
    for (let k = 0; k < 5; k++) expect(props[k * PROP_STRIDE + 5]).toBe([0, 0, 3, 3, 11][k]);
  });
});

/** RGB565 (6, 50, 6): a mid green. */
const GROUND_565 = (6 << 11) | (50 << 5) | 6;

/** A synthetic LOD-0 chunk with random heights and random diagonal bits. */
function syntheticChunk(seed: number, cells = 8): ChunkData {
  let s = seed;
  const rnd = () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296);
  const posts = (cells + 1) ** 2;
  const heights = new Float32Array(posts).map(() => Math.fround(rnd() * 40 - 10));
  const diagonal = new Uint8Array((cells * cells + 7) >> 3).map(() => Math.floor(rnd() * 256));
  return {
    cx: 0, cz: 0, originX: 0, originY: 0, originZ: 0, spacing: 4, cells, heights, diagonal,
    holes: new Uint8Array(diagonal.length), surface: new Uint8Array(cells * cells), ground: new Uint16Array(posts).fill(GROUND_565),
    ao: new Uint8Array(posts).fill(255), horizon: new Uint8Array(posts * 8),
    water: null, wet: null,
    assets: new Uint16Array(0), instances: [],
  };
}

describe('D7: the walk sampler reads the triangles the mesh draws', () => {
  it('sampleGround equals the height of the LOD-0 mesh triangle containing the point', () => {
    for (let seed = 1; seed <= 5; seed++) {
      const c = syntheticChunk(seed);
      const mesh = buildTerrainArrays(c, 0);
      const pos = mesh.positions;
      for (let k = 0; k < 400; k++) {
        const x = ((k * 7919) % 3200) / 100, z = ((k * 104729) % 3200) / 100; // inside the 32 m chunk
        let found = NaN;
        for (let t = 0; t < mesh.triangles && Number.isNaN(found); t++) {
          const o = t * 9;
          const ax = pos[o]!, ay = pos[o + 1]!, az = pos[o + 2]!, bx = pos[o + 3]!, by = pos[o + 4]!, bz = pos[o + 5]!, cx = pos[o + 6]!, cy = pos[o + 7]!, cz = pos[o + 8]!;
          const det = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
          const l1 = ((bz - cz) * (x - cx) + (cx - bx) * (z - cz)) / det;
          const l2 = ((cz - az) * (x - cx) + (ax - cx) * (z - cz)) / det;
          const l3 = 1 - l1 - l2;
          if (l1 >= -1e-9 && l2 >= -1e-9 && l3 >= -1e-9) found = l1 * ay + l2 * by + l3 * cy;
        }
        expect(sampleGround(c.heights, c.diagonal, c.cells, c.spacing, x, z)).toBeCloseTo(found, 4);
      }
    }
  });

  it('every LOD-0 terrain triangle has an up-facing normal and is emitted clockwise from above (D12 rule)', () => {
    const c = syntheticChunk(9);
    const m = buildTerrainArrays(c, 0);
    const cellTris = c.cells * c.cells * 2; // the skirts that follow (every LOD since the crack fix) are vertical
    for (let t = 0; t < cellTris; t++) {
      const o = t * 9, p = m.positions;
      // emitted order (a, c, b) of a CCW-from-+Y triangle ⇒ the emitted cross product points DOWN
      const ux = p[o + 3]! - p[o]!, uz = p[o + 5]! - p[o + 2]!, vx = p[o + 6]! - p[o]!, vz = p[o + 8]! - p[o + 2]!;
      expect(uz * vx - ux * vz).toBeLessThan(0);
      expect(m.normals[o + 1]!).toBeGreaterThan(0);
    }
  });

  it('cell triangles reproduce their corner posts and the flip rule matches C# ChooseDiagonal', () => {
    for (const flip of [false, true]) {
      expect(cellHeight(1, 2, 3, 4, flip, 0, 0)).toBeCloseTo(1);
      expect(cellHeight(1, 2, 3, 4, flip, 1, 0)).toBeCloseTo(2);
      expect(cellHeight(1, 2, 3, 4, flip, 0, 1)).toBeCloseTo(3);
      expect(cellHeight(1, 2, 3, 4, flip, 1, 1)).toBeCloseTo(4);
    }
    expect(chooseFlip(0, 0, 0, 0)).toBe(false);
    expect(chooseFlip(0, 5, 3, 0)).toBe(false);
    expect(chooseFlip(5, 0, 0, 1)).toBe(true);
  });

  it('LOD skirts carry up normals and no rock tint', () => {
    const c = syntheticChunk(3);
    const m = buildTerrainArrays(c, 1);
    const terrainTris = (c.cells / 2) ** 2 * 2;
    for (let t = terrainTris; t < m.triangles; t++) {
      expect(m.normals[t * 9 + 1]).toBe(1);
      expect(m.colors[t * 12 + 1]).toBeCloseTo(50 / 63, 5); // GROUND_565's green, unrocked
    }
    expect(getBit(c.diagonal, 0)).toBeTypeOf('boolean');
  });
});

describe('editor helpers', () => {
  it('param paths get/set nested values and merge deeply', () => {
    const p = { size_m: 16384, continent: { land_fraction: 0.45, ranges: 3 } };
    setPath(p, 'continent.land_fraction', 0.5);
    expect(getPath(p, 'continent.land_fraction')).toBe(0.5);
    expect(getPath(p, 'continent.missing')).toBeUndefined();
    expect(mergeParams(p, { continent: { ranges: 5 } })).toEqual({ size_m: 16384, continent: { land_fraction: 0.5, ranges: 5 } });
  });

  it('number fields reject empty/invalid input and clamp', () => {
    expect(clampField('', 0, 1, false)).toBeNull();
    expect(clampField('abc', 0, 1, false)).toBeNull();
    expect(clampField('7', 0, 5, true)).toBe(5);
    expect(clampField('2.6', 0, 5, true)).toBe(3);
  });

  it('URL state round-trips, keeps foreign keys, and stores only non-default params', () => {
    const defaults = { size_m: 16384, continent: { land_fraction: 0.45, ranges: 3 } };
    const params = { size_m: 16384, continent: { land_fraction: 0.5, ranges: 3 } };
    expect(diffParams(params, defaults)).toEqual({ continent: { land_fraction: 0.5 } });
    const q = encodeState({ seed: '42', params, cam: { x: 1.5, y: 2, z: -3, pitch: -0.2, yaw: 0.7 }, viewDistanceM: 2000 }, defaults, new URLSearchParams('lwr=0&perfGpu=1&seed=9'));
    expect(q.get('lwr')).toBe('0');
    expect(q.get('perfGpu')).toBe('1');
    const s = decodeState(q);
    expect(s.seed).toBe('42');
    expect(mergeParams(defaults, s.params)).toEqual(params);
    expect(s.cam).toEqual({ x: 1.5, y: 2, z: -3, pitch: -0.2, yaw: 0.7 });
    expect(s.viewDistanceM).toBe(2000);
  });

  it('distance to a chunk square is 0 inside and Euclidean outside', () => {
    expect(distToChunk(10, 10, 0, 0, 0, 256)).toBe(0);
    expect(distToChunk(-3, -4, 0, 0, 0, 256)).toBe(5);
    expect(distToChunk(300, 10, 0, 0, 0, 256)).toBe(44);
  });
});

describe('patch terrain (D21 study)', () => {
  it('packs surface ids in bits 0-4, the wet bit in bit 5 and the LOD-0 diagonal bit in bit 7, cell for cell', () => {
    const n = 8;
    const surface = new Uint8Array(n * n).map((_, k) => k % 17);
    const diagonal = new Uint8Array((n * n) / 8).map((_, k) => (k * 37) & 255);
    const wet = new Uint8Array((n * n) / 8).map((_, k) => (k * 91 + 5) & 255);
    const packed = packCellFlags(surface, diagonal, wet, n);
    const dry = packCellFlags(surface, diagonal, null, n);
    for (let k = 0; k < n * n; k++) {
      expect(packed[k]! & 31).toBe(surface[k]);
      expect(((packed[k]! >> 5) & 1) === 1).toBe(getBit(wet, k));
      expect((packed[k]! >> 7) === 1).toBe(getBit(diagonal, k));
      expect(packed[k]! & 0x40).toBe(0);
      expect(dry[k]! & 0x20).toBe(0);
    }
  });
});

/** A synthetic hillside: steep random relief and a diagonal bit that is set for exactly half of the cells, shuffled. */
function hillside(n: number, seed: number): ChunkData {
  let s = seed >>> 0;
  const rnd = () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296);
  const pps = n + 1;
  const heights = new Float32Array(pps * pps).map((_, k) => Math.fround(40 + (k % pps) * 2.5 + Math.floor(k / pps) * 1.5 + (rnd() - 0.5) * 12));
  const order = Array.from({ length: n * n }, (_, k) => k).sort(() => rnd() - 0.5);
  const diagonal = new Uint8Array(Math.ceil((n * n) / 8));
  for (const k of order.slice(0, (n * n) / 2)) diagonal[k >> 3]! |= 1 << (k & 7);
  return {
    cx: 3, cz: 5, originX: 768, originY: 0, originZ: 1280, spacing: 4, cells: n, heights, diagonal,
    holes: new Uint8Array(diagonal.length), surface: new Uint8Array(n * n).map((_, k) => 2 + (k % 11)),
    ground: new Uint16Array(pps * pps).map((_, k) => Math.imul(k + 1, 2654435761) >>> 16),
    ao: new Uint8Array(pps * pps).map((_, k) => (k * 37) % 256), horizon: new Uint8Array(pps * pps * 8).map((_, k) => (k * 101) % 256),
    water: null, wet: null, assets: new Uint16Array(0), instances: [],
  };
}

describe('patch terrain honours the stored diagonal (D7, mmo-main condition for D21 option C)', () => {
  const c = hillside(64, 7);

  it('the fixture flips half of its cells', () => {
    let set = 0;
    for (let k = 0; k < 64 * 64; k++) if (getBit(c.diagonal, k)) set++;
    expect(set).toBe(2048);
  });

  for (const lod of [0, 1, 2, 3, 4]) {
    it(`LOD ${lod}: every patch triangle equals mode A's triangle (positions exact), skirts included`, () => {
      const a = buildTerrainArrays(c, lod);
      const codes = buildPatchPositions(64, lod);
      const m = 64 >> lod;
      let differing = 0;
      for (let v = 0; v < codes.length / 3; v++) {
        const A = codes[v * 3]!, B = codes[v * 3 + 1]!, code = codes[v * 3 + 2]!;
        const pv = patchVertex(c, lod, A, B, code);
        // Mode A's vertex index for the same (cell|segment, triangle, corner): cells first, then skirts interleaved N S W E per segment.
        const t = Math.floor((code % 6) / 3), k = code % 3;
        const tri = code < 6 ? (B * m + A) * 2 + t : m * m * 2 + A * 8 + B * 2 + t;
        const o = (tri * 3 + k) * 3;
        if (a.positions[o] !== Math.fround(pv.x) || a.positions[o + 1] !== Math.fround(pv.y) || a.positions[o + 2] !== Math.fround(pv.z)) differing++;
      }
      expect(differing).toBe(0);
    });
  }

  it('LOD 0 uses the stored bit for every cell, LOD ≥ 1 the chooseFlip rule', () => {
    for (let k = 0; k < 64 * 64; k++) expect(patchVertex(c, 0, k % 64, Math.floor(k / 64), 0).flip).toBe(getBit(c.diagonal, k));
    const v = patchVertex(c, 1, 3, 4, 0);
    const pps = 65, H = (i: number, j: number) => c.heights[j * pps + i]!;
    expect(v.flip).toBe(chooseFlip(H(6, 8), H(8, 8), H(6, 10), H(8, 10)));
  });

  it('the rendered LOD-0 surface matches the collision sampler within 1 mm at 10 000 random points', () => {
    let s = 99;
    const rnd = () => ((s = (Math.imul(s, 1664525) + 1013904223) >>> 0) / 4294967296);
    let worst = 0;
    for (let q = 0; q < 10_000; q++) {
      const x = rnd() * 256, z = rnd() * 256;
      const d = Math.abs(patchSurfaceHeight(c, x, z) - sampleGround(c.heights, c.diagonal, 64, 4, x, z));
      worst = Math.max(worst, Number.isNaN(d) ? Infinity : d);
    }
    expect(worst).toBeLessThanOrEqual(0.001);
  });
});

describe('R4: test oracles stay out of the runtime (mmo-main, D24)', () => {
  it('no runtime module imports the shader twin, and only dev/ imports the reference meshes', async () => {
    const { readdirSync, statSync } = await import('node:fs');
    const { join } = await import('node:path');
    const root = new URL('../src/', import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1');
    const files: string[] = [];
    const walk = (d: string) => {
      for (const f of readdirSync(d)) {
        const p = join(d, f);
        if (statSync(p).isDirectory()) walk(p);
        else if (p.endsWith('.ts')) files.push(p);
      }
    };
    walk(root);
    expect(files.length).toBeGreaterThan(10);
    // Every module specifier of a file: static imports (multi-line included), re-exports and dynamic imports.
    const specifiers = (src: string) => [
      ...[...src.matchAll(/\b(?:import|export)\b[^;'"]*?\bfrom\s*['"]([^'"]+)['"]/g)].map((m) => m[1]!),
      ...[...src.matchAll(/^\s*import\s*['"]([^'"]+)['"]/gm)].map((m) => m[1]!),
    ];
    const dynamic = (src: string) => [...src.matchAll(/import\(\s*['"]([^'"]+)['"]\s*\)/g)].map((m) => m[1]!);
    for (const f of files) {
      const src = readFileSync(f, 'utf8');
      const isDev = f.slice(root.length).split(/[\\/]/).includes('dev');
      const stat = specifiers(src), all = [...stat, ...dynamic(src)];
      expect(all.filter((s) => /patch-twin/.test(s)), f).toEqual([]);
      // Outside dev/, nothing statically imports dev/ (the reference meshes, the probes): dev code is loaded on demand only.
      if (!isDev) expect(stat.filter((s) => /(^|\/)dev\//.test(s) || /reference-mesh/.test(s)), f).toEqual([]);
    }
    // main.ts reaches dev/ through dynamic imports only.
    const main = readFileSync(join(root, 'main.ts'), 'utf8');
    expect(dynamic(main).filter((s) => s.startsWith('./dev/')).length).toBeGreaterThan(0);
  });
});

describe('per-LOD tiles (D24 atlases): a coarser tile derives exactly from any finer one', () => {
  // The hillside plus a lake: water 2 m above ground on a disc, shore posts storing the lake level next to it.
  const base = hillside(64, 11);
  const water = new Float32Array(base.heights);
  const wet = new Uint8Array(base.diagonal.length);
  for (let j = 0; j < 64; j++) {
    for (let i = 0; i < 64; i++) {
      const d = Math.hypot(i - 30, j - 34);
      if (d < 14) wet[(j * 64 + i) >> 3]! |= 1 << ((j * 64 + i) & 7);
    }
  }
  for (let j = 0; j <= 64; j++) for (let i = 0; i <= 64; i++) if (Math.hypot(i - 30, j - 34) < 15) water[j * 65 + i] = Math.fround(base.heights[j * 65 + i]! + 2);
  const c: ChunkData = { ...base, water, wet };

  for (const lod of [1, 2, 3, 4]) {
    it(`LOD ${lod}: chained 0 → … → ${lod} equals direct 0 → ${lod}, every array`, () => {
      const direct = downsample(fullTile(c), lod);
      let chained = fullTile(c);
      for (let k = 1; k <= lod; k++) chained = downsample(chained, k);
      for (const key of ['H', 'G', 'A', 'L', 'E', 'F', 'W', 'B'] as const) expect(Array.from(chained[key]!), key).toEqual(Array.from(direct[key]!));
    });
  }

  it('the LOD-0 tile reproduces the chunk: posts, flags (surface | wet | diagonal), skirt depth = min of the segment ends', () => {
    const t = fullTile(c);
    expect(Array.from(t.H)).toEqual(Array.from(c.heights));
    for (let k = 0; k < 64 * 64; k++) {
      expect(t.F[k]! & 31).toBe(c.surface[k]! & 31);
      expect(((t.F[k]! >> 5) & 1) === 1).toBe(getBit(wet, k));
      expect((t.F[k]! >> 7) === 1).toBe(getBit(c.diagonal, k));
    }
    expect(t.E[5]).toBe(Math.min(c.heights[5]!, c.heights[6]!));
  });

  it('LOD-k skirt depth equals the reference mesh rule: min of all LOD-0 posts along the segment', () => {
    for (const lod of [1, 2, 3, 4]) {
      const t = downsample(fullTile(c), lod), st = 1 << lod, r = 64 >> lod;
      for (let s = 0; s < r; s++) {
        let north = Infinity, east = Infinity;
        for (let q = s * st; q <= (s + 1) * st; q++) {
          north = Math.min(north, c.heights[q]!);
          east = Math.min(east, c.heights[q * 65 + 64]!);
        }
        expect(t.E[s]).toBe(north);
        expect(t.E[3 * r + s]).toBe(east);
      }
    }
  });

  it('water blocks: drawn iff any post is shore or any fine cell is wet, level = max shore level (reference rule)', () => {
    for (const lod of [0, 1, 2, 3]) {
      const t = downsample(fullTile(c), lod), st = 1 << lod, r = 64 >> lod;
      for (let J = 0; J < r; J++) {
        for (let I = 0; I < r; I++) {
          let level = -Infinity, anyWet = false;
          for (let j = J * st; j <= (J + 1) * st; j++) for (let i = I * st; i <= (I + 1) * st; i++) if (water[j * 65 + i] !== c.heights[j * 65 + i]) level = Math.max(level, water[j * 65 + i]!);
          for (let j = J * st; j < (J + 1) * st; j++) for (let i = I * st; i < (I + 1) * st; i++) anyWet ||= getBit(wet, j * 64 + i);
          const want = level > -Infinity ? level : anyWet ? NO_SHORE : NOT_DRAWN;
          expect(t.B![J * r + I], `lod ${lod} block ${I},${J}`).toBe(Math.fround(want));
        }
      }
    }
  });

  it('refining a coarse tile is refused (the streamer refetches instead)', () => {
    expect(() => downsample(downsample(fullTile(c), 3), 2)).toThrow();
  });
});

describe('prop LOD selection (selectLevels): the reader rule plus the impostor fade band', () => {
  const errs = [0, 0.1, 0.2]; // mesh levels' error, metres
  const perErr = 100; // pixels per metre at 1 m / t: level k from errorM × 100 m
  it('picks the last mesh level whose switch distance is reached', () => {
    expect(selectLevels(5, errs, 0.4, perErr)).toEqual({ mesh: 0, impostor: false });
    expect(selectLevels(10, errs, 0.4, perErr)).toEqual({ mesh: 1, impostor: false });
    expect(selectLevels(25, errs, 0.4, perErr)).toEqual({ mesh: 2, impostor: false });
  });
  it('draws BOTH the last mesh level and the impostor inside the fade band [sw, 1.15 sw], the impostor alone beyond', () => {
    expect(selectLevels(40, errs, 0.4, perErr)).toEqual({ mesh: 2, impostor: true });
    expect(selectLevels(45.9, errs, 0.4, perErr)).toEqual({ mesh: 2, impostor: true });
    expect(selectLevels(46, errs, 0.4, perErr)).toEqual({ mesh: -1, impostor: true });
  });
  it('without an impostor the last mesh level draws at any distance', () => {
    expect(selectLevels(1e6, errs, Infinity, perErr)).toEqual({ mesh: 2, impostor: false });
  });
});

describe('reference water rules (the oracle the water shader is checked against)', () => {
  // Flat ground at 10 m; a river crossing column 2..3 (wet cells), water 10.5 m on its posts; one sea corner chunk.
  const n = 8, pps = n + 1;
  const mk = (ground: (i: number, j: number) => number, waterAt: (i: number, j: number) => number | null, wetCell: (i: number, j: number) => boolean): ChunkData => {
    const heights = new Float32Array(pps * pps), water = new Float32Array(pps * pps), wet = new Uint8Array(n * n / 8);
    for (let j = 0; j <= n; j++) for (let i = 0; i <= n; i++) {
      heights[j * pps + i] = ground(i, j);
      water[j * pps + i] = waterAt(i, j) ?? ground(i, j);
    }
    for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) if (wetCell(i, j)) wet[(j * n + i) >> 3]! |= 1 << ((j * n + i) & 7);
    return { cx: 0, cz: 0, originX: 0, originY: 0, originZ: 0, spacing: 4, cells: n, heights, diagonal: new Uint8Array(n * n / 8), holes: new Uint8Array(n * n / 8),
      surface: new Uint8Array(n * n), ground: new Uint16Array(pps * pps), ao: new Uint8Array(pps * pps), horizon: new Uint8Array(pps * pps * 8), water, wet, assets: new Uint16Array(0), instances: [] };
  };
  it('a block with a water-carrying post: dry corners take the block highest level (flat under the bank)', () => {
    const c = mk(() => 10, (i) => (i === 3 ? 10.5 : null), (i) => i === 2 || i === 3);
    const out = buildWaterPositions(c, 0)!;
    const ys = new Set<number>();
    for (let k = 1; k < out.length; k += 3) ys.add(out[k]!);
    expect([...ys]).toEqual([Math.fround(10.5)]);
  });
  it('a wet block with NO water-carrying post: its corners sink 0.3 m under their ground (never coplanar)', () => {
    const c = mk(() => 10, () => null, (i, j) => i === 2 && j === 2);
    const out = buildWaterPositions(c, 0)!;
    expect(out.length).toBe(18);
    for (let k = 1; k < out.length; k += 3) expect(out[k]).toBe(Math.fround(10 - Math.fround(0.3)));
  });
  it('near-sea-level water touching ground under the sea is not drawn (the sea plane takes over at a river mouth)', () => {
    // Ground under the sea for i < 4, river water at 0.5 m on i < 5: columns 0..3 touch an under-sea corner (column 3 straddles
    // the coast) and are dropped; column 4 has all corners on land and stays.
    const c = mk((i) => (i < 4 ? -2 : 10), (i) => (i < 5 ? 10.5 : null), (i) => i < 5);
    const lowWater = mk((i) => (i < 4 ? -2 : 0.2), (i) => (i < 5 ? 0.5 : null), (i) => i < 5);
    const out = buildWaterPositions(lowWater, 0, 0)!;
    expect(out.length).toBe(n * 18);
    for (let k = 0; k < out.length; k += 3) expect(out[k]! >= 4 * 4 && out[k]! <= 5 * 4).toBe(true);
    // The same layout with the water 10 m up (a lake, not a mouth) draws every wet column.
    expect(buildWaterPositions(c, 0, 0)!.length).toBe(5 * n * 18);
  });
  it('a block holding river water AT sea level is the hand-over to the sea and is not drawn, even with a high corner', () => {
    // Bake output at a mouth: water at sea level over under-sea ground (i < 4), the river's coarse profile 8 m up just inland.
    const c = mk((i) => (i < 4 ? -5 : 0.7), (i) => (i < 4 ? 0 : i < 6 ? 8.4 : null), (i) => i < 6);
    const out = buildWaterPositions(c, 0, 0)!;
    // Columns 0..3 (sea-level corners) are dropped; columns 4 and 5 (all corners at 8.4 m over land) stay.
    expect(out.length).toBe(2 * n * 18);
    for (let k = 0; k < out.length; k += 3) expect(out[k]! >= 4 * 4).toBe(true);
    // A DRY corner on ground under the sea is sea too: the river at 3.9 m beside it must not stretch over it.
    const dry = mk((i) => (i < 4 ? -1 : 2.3), (i) => (i >= 4 && i < 6 ? 3.9 : null), (i) => i >= 4 && i < 6);
    const d = buildWaterPositions(dry, 0, 0)!;
    expect(d.length).toBe(2 * n * 18); // column 3 (dry under-sea corner + river corner) dropped; columns 4, 5 (all land) kept
    for (let k = 0; k < d.length; k += 3) expect(d[k]! >= 4 * 4).toBe(true);
  });
  it('a lake standing well above the sea draws even where its bed dips under sea level', () => {
    const c = mk((i) => (i < 4 ? -40 : 10), (i) => (i < 4 ? 21 : null), (i) => i < 4);
    const out = buildWaterPositions(c, 0, 0)!;
    expect(out.length).toBe(4 * n * 18); // columns 0..3: the under-sea cells too
  });
});

describe('roads as a terrain layer (item 6, D25)', () => {
  const field = (decks: { x: number; z: number; dx: number; dz: number; half_length: number; half_width: number }[] = []) =>
    buildRoadField([{ points: [0, 18, 64, 18] }], 2.5, decks, 0, 16);
  const at = (f: Uint8Array, x: number, z: number, side = 16, res = ROAD_RES_M) => sampleRoadEdge(f, 0, side, res, x, z);

  it('stores the offset to the centreline + half width: the edge distance per texel (negative on the road, far away beyond reach)', () => {
    const f = field();
    expect(at(f, 30, 18)).toBeCloseTo(-2.5, 1); // texel centre (30, 18) on the centreline, half width 2.5
    expect(at(f, 30, 26)).toBeCloseTo(8 - 2.5, 1); // texel centre z 26: 8 m away → 5.5 m from the edge
    expect(at(f, 30, 62)).toBeGreaterThan(15); // beyond reach: FAR
  });

  it('bilinear reads stay exact between texels at 8 m (worlds > 32 km): the road never breaks into per-texel blobs', () => {
    // Centreline at z = 20 lies midway between texel centres 16 and 24: a scalar field reads +1.5 m there (off the road).
    const side = 16, res = 8;
    const f = buildRoadField([{ points: [0, 20, 128, 20] }], 2.5, [], 0, side, res);
    for (let x = 10; x < 118; x += 1.7) {
      expect(at(f, x, 20, side, res)).toBeCloseTo(-2.5, 0);
      expect(at(f, x, 22.5, side, res)).toBeCloseTo(0, 0);
      expect(at(f, x, 26, side, res)).toBeGreaterThan(2);
    }
    // A diagonal road too (the offset is affine in position for any direction).
    const g = buildRoadField([{ points: [0, 0, 128, 128] }], 2.5, [], 0, side, res);
    for (let s = 12; s < 116; s += 3.1) expect(at(g, s, s, side, res)).toBeCloseTo(-2.5, 0);
  });

  it('merges overlapping lines (min) and keeps the half width of each lane', () => {
    const f = buildRoadField([{ points: [0, 18, 64, 18] }, { points: [30, 0, 30, 64], half: 1 }], 2.5, [], 0, 16);
    expect(at(f, 30, 18)).toBeLessThan(0);
    expect(at(f, 30, 50)).toBeCloseTo(-1, 1); // on the lane (centre x 30), half 1
  });

  it('leaves the field empty under a bridge deck', () => {
    const f = field([{ x: 30, z: 18, dx: 1, dz: 0, half_length: 6, half_width: 3 }]);
    expect(at(f, 30, 18)).toBeGreaterThan(15);
    expect(at(f, 50, 18)).toBeLessThan(0);
  });
});

describe('ground + AO packing in the heights atlas (schema 3)', () => {
  it('G + A·65536 is an exact float32 for every AO byte and the extreme colours', () => {
    for (let a = 0; a < 256; a++) {
      for (const g of [0, 1, 0x7fff, 0xfffe, 0xffff]) {
        const v = Math.fround(g + a * 65536);
        expect(v).toBe(g + a * 65536);
        expect(Math.trunc(v) & 65535).toBe(g);
        expect((Math.trunc(v) >> 16) & 255).toBe(a);
      }
    }
  });

  it('the shader truncates the packed value: v + 0.5 rounds to even above 2^23 and corrupts the low bit or carries into AO', () => {
    // Found by the GPU parity check: colour error 255/31 (one 5-bit step) whenever AO ≥ 128.
    expect(Math.fround(16711681 + 0.5)).toBe(16711682);
    const src = readFileSync(new URL('../src/render/terrain-patch.ts', import.meta.url), 'utf8');
    const reads = src.split('\n').filter(l => l.includes('terraR + 5 + j'));
    expect(reads.length).toBe(2);
    for (const l of reads) {
      expect(l).not.toContain('+ 0.5)');
    }
  });
});

describe('sky and day ramp (item 4)', () => {
  it('the sun rises in the east, culminates in the south at noon and sets in the west', () => {
    const rise = sunDirection(6), noon = sunDirection(12), set = sunDirection(18), night = sunDirection(0);
    expect(rise.x).toBeCloseTo(1, 6);
    expect(rise.y).toBeCloseTo(0, 6);
    expect(set.x).toBeCloseTo(-1, 6);
    expect(noon.z).toBeGreaterThan(0); // +Z is south (D16: −Z is north)
    expect((Math.asin(noon.y) * 180) / Math.PI).toBeCloseTo(62, 6);
    expect(night.y).toBeLessThan(0);
  });

  it('the ramp interpolates between keys and clamps outside them', () => {
    expect(rampAt(-90).sunI).toBe(0);
    expect(rampAt(90).hemiI).toBe(0.55);
    const a = rampAt(4), b = rampAt(12), mid = rampAt(8);
    expect(mid.sunI).toBeCloseTo((a.sunI + b.sunI) / 2, 9);
    expect(mid.horizon[0]).toBeCloseTo((a.horizon[0] + b.horizon[0]) / 2, 9);
  });

  it('the day keys keep the pre-item-4 lighting and shade', () => {
    const k = rampAt(45);
    expect(k.hemiI).toBe(0.55);
    expect(k.ground).toEqual([0.35, 0.33, 0.3]);
    expect(k.shade).toEqual([0.3, 0.37, 0.5]);
  });

  it('the sky GLSL survives Babylon include-argument substitution (no "color" in it)', () => {
    expect(SKY_FOG_GLSL.toLowerCase()).not.toContain('color');
  });

  it('time of day round-trips through the URL and rejects junk', () => {
    const q = encodeState({ seed: '1', params: {}, cam: null, viewDistanceM: null, timeOfDay: 18.25 }, {}, new URLSearchParams());
    expect(decodeState(q).timeOfDay).toBeCloseTo(18.3, 6);
    expect(decodeState(new URLSearchParams('tod=abc')).timeOfDay).toBeNull();
    expect(decodeState(new URLSearchParams('tod=30')).timeOfDay).toBeNull();
    expect(decodeState(new URLSearchParams('')).timeOfDay).toBeNull();
  });
});

describe('near-camera grass (item 4b)', () => {
  it('a candidate is a pure function of its world grid cell and stays inside it', () => {
    const a = candidate(123, -45, { x: 0, z: 0, rank: 0, yaw: 0, vary: 0, pick: 0 });
    const b = candidate(123, -45, { x: 9, z: 9, rank: 9, yaw: 9, vary: 9, pick: 9 });
    expect(b).toEqual(a);
    expect(a.x).toBeGreaterThanOrEqual(123 * GRID_M);
    expect(a.x).toBeLessThan(124 * GRID_M);
    expect(a.z).toBeGreaterThanOrEqual(-45 * GRID_M);
    expect(a.z).toBeLessThan(-44 * GRID_M);
  });

  it('ranks and picks spread uniformly', () => {
    let low = 0, picks = 0;
    const c = { x: 0, z: 0, rank: 0, yaw: 0, vary: 0, pick: 0 };
    for (let i = 0; i < 100; i++) {
      for (let j = 0; j < 100; j++) {
        candidate(i, j, c);
        if (c.rank < 128) low++;
        if (c.pick < 0.1) picks++;
      }
    }
    expect(low / 10000).toBeGreaterThan(0.45);
    expect(low / 10000).toBeLessThan(0.55);
    expect(picks / 10000).toBeGreaterThan(0.08);
    expect(picks / 10000).toBeLessThan(0.12);
  });

  it('clumps: bare gaps and dense tufts at strength 1, mean near 1, uniform at strength 0', () => {
    let gaps = 0, dense = 0, sum = 0;
    const n = 200 * 200;
    for (let i = 0; i < 200; i++) {
      for (let j = 0; j < 200; j++) {
        const v = clump(i * 0.5, j * 0.5, 1);
        sum += v;
        if (v < 0.05) gaps++;
        if (v > 1.5) dense++;
        expect(clump(i * 0.5, j * 0.5, 0)).toBe(1);
      }
    }
    expect(gaps / n).toBeGreaterThan(0.15);
    expect(dense / n).toBeGreaterThan(0.15);
    expect(sum / n).toBeGreaterThan(0.75);
    expect(sum / n).toBeLessThan(1.25);
  });

  it('one density, clump and height per C# surface (Surfaces.Table: 19 ids), none on dirt, sand, beds, roads and town ground', () => {
    expect(SURFACE_DENSITY.length).toBe(19);
    expect(SURFACE_CLUMP.length).toBe(19);
    expect(SURFACE_HEIGHT_M.length).toBe(19);
    expect(SURFACE_HEIGHT_M[7]).toBeLessThan(SURFACE_HEIGHT_M[3]!); // forest floor shorter than grassland
    expect(Math.max(...SURFACE_HEIGHT_M) * 1.2).toBeLessThan(1); // no blade reaches 1 m (knight 2.2 m)
    for (const id of [1, 2, 6, 11, 13, 14, 15, 16]) expect(SURFACE_DENSITY[id]).toBe(0);
    expect(SURFACE_DENSITY[3]).toBe(1); // grassland is the densest
  });

  it('the tint is the ground colour in linear space, gained and slightly greener', () => {
    const t = new Float32Array(4);
    grassTint(0.5, 0.5, 0.5, t, 0, 1.4);
    const lin = Math.pow(0.5, 2.2) * 1.4;
    expect(t[1]).toBeGreaterThan(lin);
    expect(t[0]).toBeLessThan(lin);
    expect(t[3]).toBe(1);
  });
});

describe('kit draw (item 1: RENDR multi-draw, one draw per atlas)', () => {
  it('bakes the texture matrix into UVs exactly as Babylon applies it (scale, offset, rotation)', () => {
    const scene = new Scene(new NullEngine());
    const tex = new Texture(null, scene);
    tex.uScale = 14.6455269;
    tex.vScale = 3.50573111;
    tex.uOffset = 0.0311792493;
    tex.vOffset = 0.262984514;
    const uv = [0, 0, 1, 0, 0, 1, 0.25, 0.75, 0.031, 0.042];
    const m = tex.getTextureMatrix();
    const out = bakeUvArray(uv, m.asArray());
    for (let i = 0; i < uv.length; i += 2) {
      // KHR_texture_transform without rotation: uv × scale + offset
      expect(out[i]).toBeCloseTo(uv[i]! * tex.uScale + tex.uOffset, 5);
      expect(out[i + 1]).toBeCloseTo(uv[i + 1]! * tex.vScale + tex.vOffset, 5);
    }
    tex.wAng = 0.7; // a rotation too (none in today's catalogue, but the bake must not assume it)
    const mr = tex.getTextureMatrix();
    const outR = bakeUvArray(uv, mr.asArray());
    const v = Vector3.TransformNormal(new Vector3(0.25, 0.75, 1), mr); // the shader's vec2(M * vec4(uv, 1, 0))
    expect(outR[6]).toBeCloseTo(v.x, 5);
    expect(outR[7]).toBeCloseTo(v.y, 5);
    scene.getEngine().dispose();
  });

  it('packs tints above 1 within one step of TINT_MAX / 255 (props reach 1.144, accents 1.10)', () => {
    const decode = (t: number) => [(t >> 16) & 255, (t >> 8) & 255, t & 255].map((q) => (q * TINT_MAX) / 255);
    for (const [r, g, b] of [[1.144, 1.1, 0.864], [0.85, 0.85, 0.85], [1, 1, 1], [0, 0.5, 1.99]] as const) {
      const d = decode(packTint(r, g, b, TINT_MAX));
      expect(Math.abs(d[0]! - r)).toBeLessThanOrEqual(TINT_MAX / 255 / 2 + 1e-9);
      expect(Math.abs(d[1]! - g)).toBeLessThanOrEqual(TINT_MAX / 255 / 2 + 1e-9);
      expect(Math.abs(d[2]! - b)).toBeLessThanOrEqual(TINT_MAX / 255 / 2 + 1e-9);
    }
  });
});

describe('impostor pool (item 2: every impostor in one draw)', () => {
  it('derives the pooled shader from ASSET\'s impostor shader (per-asset table, arrays, single sRGB decode, fog)', () => {
    const vs = ShaderStore.ShadersStore['mmorpgImpostorVertexShader'];
    const fs = ShaderStore.ShadersStore['mmorpgImpostorFragmentShader'];
    expect(vs).toBeTruthy();
    const { v, f } = derivePoolShaders(vs!, fs!);
    expect(v).not.toMatch(/uniform vec3 center;|uniform float radius;/);
    expect(v).toContain('attribute float impLayer;');
    expect(f).toContain('vec3 c = a.rgb *'); // sRGB arrays: no second decode
    expect(f).not.toContain('uniform float fadeStart;');
    expect(f).toContain('texture(normalTex, vec3(vUv1, vLayers.y))');
  });

  it('accepts only the catalogue-71 impostor layout', () => {
    const ok = { grid: [8, 3], yaws: 8, elevations_deg: [0, 40], top: true } as never;
    expect(fitsPool(ok)).toBe(true);
    expect(fitsPool({ grid: [8, 4], yaws: 8, elevations_deg: [0, 40], top: true } as never)).toBe(false);
    expect(fitsPool({ grid: [8, 3], yaws: 8, elevations_deg: [0, 30], top: true } as never)).toBe(false);
  });
});

describe('building footprint field (item 7, wall-base line)', () => {
  const at = (f: Uint8Array, x: number, z: number) => roadEdgeDistance(f[Math.floor(z / ROAD_RES_M) * 16 + Math.floor(x / ROAD_RES_M)]!);
  it('stores the signed distance to the nearest footprint rectangle (negative inside), rotated by the yaw', () => {
    const box = { x: 34, z: 34, sin: 0, cos: 1, min_x: -6, min_z: -2, max_x: 6, max_z: 2 };
    const f = buildFootprintField([box], 0, 16);
    expect(at(f, 30, 34)).toBeCloseTo(-2, 1); // texel centre (30, 34) inside, 2 m from the long walls
    expect(at(f, 30, 42)).toBeCloseTo(6, 1); // 8 m from the centre on z, half depth 2
    expect(at(f, 46, 34)).toBeCloseTo(6, 1); // 12 m on x, half width 6
    const r = buildFootprintField([{ ...box, sin: 1, cos: 0 }], 0, 16); // a quarter turn swaps the extents
    expect(at(r, 30, 42)).toBeCloseTo(Math.SQRT2 * 2, 1); // off a corner: 2 m beyond on each axis
    expect(at(r, 46, 34)).toBeCloseTo(10, 1);
  });
});

describe('injected GLSL (review 2026-11-07)', () => {
  it('has no // comments: Babylon splits shader lines on ";", a comment tail can become code', () => {
    const glsl = { SKY_FOG_GLSL, DEFINITIONS, MAIN, WATER_DEFINITIONS, WATER_MAIN, WATER_FRAGMENT_DEFINITIONS, WATER_FRAGMENT_MAIN };
    for (const [name, src] of Object.entries(glsl)) {
      expect(src.includes('//'), name).toBe(false);
    }
  });
});
