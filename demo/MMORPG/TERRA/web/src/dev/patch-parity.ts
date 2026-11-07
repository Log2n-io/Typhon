// GPU parity check for the D24 patch shaders (mmo-main's D7 condition): runs the REAL injected GLSL (terrain-patch.ts) through
// WebGL2 transform feedback on a real chunk, and compares every emitted vertex with the M0–M3 reference meshes
// (dev/reference-mesh.ts) placed at the chunk origin, as the GPU would place them.
//  - terrain: triangle positions must match exactly; normal and colour errors are reported (float32 GPU vs double CPU);
//  - water: every wet block must match the reference's block exactly, every dry block must collapse to a point.
// It drives WebGL directly, so callers must run engine.wipeCaches(true) afterwards or Babylon renders with stale state.
// Dev tool, loaded on demand: `const d = await terra.dev(); d.patchParity(d.gl, chunk, lod)`.

import type { WorldManifest } from '../api';
import { chunkUrl } from '../api';
import { type ChunkData, decodeChunk, getBit } from '../bundle/chunk-codec';
import { buildPatchPositions, buildWaterPatchPositions } from '../render/patch-layout';
import { type ChunkTile, downsample, fullTile, packTile, tileDims } from '../render/patch-tile';
import { DEFINITIONS, MAIN, WATER_DEFINITIONS, WATER_MAIN } from '../render/terrain-patch';
import { buildTerrainArrays, buildWaterPositions } from './reference-mesh';

const vs = (defs: string, main: string) => `#version 300 es
#define attribute in
#define varying out
precision highp float;
precision highp int;
uniform float terraSpacing;
uniform float terraCells;
uniform float terraSeaLevel;
uniform vec3 terraSun;
uniform float terraSunShare;
in vec3 position;
${defs}
out vec3 oPos;
out vec3 oNrm;
out vec4 oCol;
void main() {
  vec3 positionUpdated = position;
  vec3 normalUpdated = vec3(0.0);
  vec4 colorUpdated = vec4(1.0);
  ${main}
  oPos = positionUpdated;
  oNrm = normalUpdated;
  oCol = colorUpdated;
  gl_Position = vec4(0.0);
}`;
const FS = `#version 300 es
precision highp float;
out vec4 c;
void main() { c = vec4(0.0); }`;

export async function fetchChunk(world: WorldManifest, cx: number, cz: number): Promise<ChunkData> {
  const r = await fetch(chunkUrl(world.bundle_id, cx, cz, world.build));
  if (!r.ok) throw new Error(`HTTP ${r.status}`);
  return decodeChunk(await r.arrayBuffer());
}

/** Fraction of cells whose stored diagonal is flipped, height range, wet cells: to pick test chunks. */
export function chunkProfile(c: ChunkData): { flips: number; relief: number; wetCells: number; hasWater: boolean } {
  let set = 0, wet = 0;
  for (let k = 0; k < c.cells * c.cells; k++) {
    if (getBit(c.diagonal, k)) set++;
    if (c.wet && getBit(c.wet, k)) wet++;
  }
  let lo = Infinity, hi = -Infinity;
  for (const h of c.heights) {
    lo = Math.min(lo, h);
    hi = Math.max(hi, h);
  }
  return { flips: set / (c.cells * c.cells), relief: hi - lo, wetCells: wet, hasWater: c.water !== null };
}

/**
 * Runs one patch through the given shader; returns 10 floats per vertex (pos, normal, colour). The chunk's tile at `lod` is
 * uploaded as a one-tile atlas, exactly as TerrainPatches packs it. `tile` overrides it (e.g. one derived through a chain of
 * downsamples, to check the CPU tile path as well).
 */
/**
 * Embeds a w × h sub-image at tile (1, 1) of a 3 × 3 atlas filled with <paramref>fill</paramref>, so the shader reads tile 4:
 * a wrong origin or row stride in terraTile reads the fill and fails (review 2026-11-07: tile 0 alone hid the strides).
 */
function embed3(src: Float32Array | Uint8Array, w: number, h: number, fill: number): Float32Array | Uint8Array {
  const out = src instanceof Float32Array ? new Float32Array(9 * w * h) : new Uint8Array(9 * w * h);
  out.fill(fill);
  for (let y = 0; y < h; y++) out.set(src.subarray(y * w, y * w + w), (h + y) * 3 * w + w);
  return out;
}

function runPatch(gl: WebGL2RenderingContext, c: ChunkData, codes: Float32Array, water: boolean, lod: number, tile?: ChunkTile, seaLevel = 0,
  atlas3 = false): Float32Array {
  const n = c.cells;
  const sh = (type: number, src: string) => {
    const s = gl.createShader(type)!;
    gl.shaderSource(s, src);
    gl.compileShader(s);
    if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s) ?? 'compile');
    return s;
  };
  const prog = gl.createProgram()!;
  const vsh = sh(gl.VERTEX_SHADER, water ? vs(DEFINITIONS + WATER_DEFINITIONS, WATER_MAIN) : vs(DEFINITIONS, MAIN));
  const fsh = sh(gl.FRAGMENT_SHADER, FS);
  gl.attachShader(prog, vsh);
  gl.attachShader(prog, fsh);
  gl.transformFeedbackVaryings(prog, ['oPos', 'oNrm', 'oCol'], gl.INTERLEAVED_ATTRIBS);
  gl.linkProgram(prog);
  if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(prog) ?? 'link');

  const t = tile ?? downsample(fullTile(c), lod);
  const packed = packTile(t);
  const d = tileDims(n, lod);
  const textures: WebGLTexture[] = [];
  const tex2d = (unit: number, internal: number, w: number, h: number, type: number, data: ArrayBufferView) => {
    const tx = gl.createTexture()!;
    textures.push(tx);
    gl.activeTexture(gl.TEXTURE0 + unit);
    gl.bindTexture(gl.TEXTURE_2D, tx);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
    gl.texImage2D(gl.TEXTURE_2D, 0, internal, w, h, 0, internal === gl.RGBA8 ? gl.RGBA : gl.RED, type, data);
  };
  gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
  gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
  const k3 = atlas3 ? 3 : 1;
  const wOf = packed.w ?? new Float32Array(d.wW * d.wH);
  tex2d(0, gl.R32F, d.hW * k3, d.hH * k3, gl.FLOAT, atlas3 ? embed3(packed.h, d.hW, d.hH, 1e6) : packed.h);
  tex2d(1, gl.R8, d.fW * k3, d.fH * k3, gl.UNSIGNED_BYTE, atlas3 ? embed3(packed.f, d.fW, d.fH, 0x55) : packed.f);
  tex2d(3, gl.R32F, d.wW * k3, d.wH * k3, gl.FLOAT, atlas3 ? embed3(wOf, d.wW, d.wH, -1e6) : wOf);
  tex2d(4, gl.RGBA8, d.lW * k3, d.lH * k3, gl.UNSIGNED_BYTE, atlas3 ? embed3(packed.l, d.lW * 4, d.lH, 0) : packed.l);
  gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);

  gl.useProgram(prog);
  const u = (name: string) => gl.getUniformLocation(prog, name);
  gl.uniform1i(u('terraHeights'), 0);
  gl.uniform1i(u('terraSurf'), 1);
  if (water) gl.uniform1i(u('terraWater'), 3);
  gl.uniform1i(u('terraLight'), 4);
  gl.uniform3f(u('terraSun'), 0.3, 0.8, 0.5);
  gl.uniform1f(u('terraSunShare'), 0.6);
  gl.uniform1f(u('terraSpacing'), c.spacing);
  gl.uniform1f(u('terraCells'), n);
  gl.uniform1f(u('terraSeaLevel'), seaLevel);

  const verts = codes.length / 3;
  const vao = gl.createVertexArray()!;
  gl.bindVertexArray(vao);
  const vb = gl.createBuffer()!;
  gl.bindBuffer(gl.ARRAY_BUFFER, vb);
  gl.bufferData(gl.ARRAY_BUFFER, codes, gl.STATIC_DRAW);
  const locP = gl.getAttribLocation(prog, 'position');
  gl.enableVertexAttribArray(locP);
  gl.vertexAttribPointer(locP, 3, gl.FLOAT, false, 0, 0);
  const locC = gl.getAttribLocation(prog, 'terraChunk');
  gl.disableVertexAttribArray(locC);
  gl.vertexAttrib4f(locC, c.originX, c.originZ, (atlas3 ? 4 : 0) * 8 + lod, water ? 0 : c.cx * 1024 + c.cz); // tile 4 = (1, 1) of 3 × 3

  const out = gl.createBuffer()!;
  gl.bindBuffer(gl.TRANSFORM_FEEDBACK_BUFFER, out);
  gl.bufferData(gl.TRANSFORM_FEEDBACK_BUFFER, verts * 10 * 4, gl.STREAM_READ);
  const tf = gl.createTransformFeedback()!;
  gl.bindTransformFeedback(gl.TRANSFORM_FEEDBACK, tf);
  gl.bindBufferBase(gl.TRANSFORM_FEEDBACK_BUFFER, 0, out);
  gl.enable(gl.RASTERIZER_DISCARD);
  gl.beginTransformFeedback(gl.TRIANGLES);
  gl.drawArrays(gl.TRIANGLES, 0, verts);
  gl.endTransformFeedback();
  gl.disable(gl.RASTERIZER_DISCARD);
  gl.bindTransformFeedback(gl.TRANSFORM_FEEDBACK, null);
  const res = new Float32Array(verts * 10);
  gl.bindBuffer(gl.TRANSFORM_FEEDBACK_BUFFER, out);
  gl.getBufferSubData(gl.TRANSFORM_FEEDBACK_BUFFER, 0, res);
  gl.bindBuffer(gl.TRANSFORM_FEEDBACK_BUFFER, null);
  gl.bindBufferBase(gl.TRANSFORM_FEEDBACK_BUFFER, 0, null);
  gl.bindVertexArray(null);
  gl.deleteBuffer(vb);
  gl.deleteBuffer(out);
  gl.deleteVertexArray(vao);
  gl.deleteTransformFeedback(tf);
  for (const t of textures) gl.deleteTexture(t);
  gl.deleteProgram(prog);
  gl.deleteShader(vsh);
  gl.deleteShader(fsh);
  return res;
}

/** Terrain: GPU patch vs reference mesh. `ref` ≠ c only for the sensitivity check (a deliberately wrong reference must fail). */
export function patchParity(gl: WebGL2RenderingContext, c: ChunkData, lod: number, ref: ChunkData = c, tile?: ChunkTile, atlas3 = false) {
  const codes = buildPatchPositions(c.cells, lod);
  const res = runPatch(gl, c, codes, false, lod, tile, 0, atlas3);
  const a = buildTerrainArrays(ref, lod);
  const m = c.cells >> lod;
  let nrmErr = 0, colErr = 0;
  const bad = new Set<number>();
  for (let v = 0; v < codes.length / 3; v++) {
    const A = codes[v * 3]!, B = codes[v * 3 + 1]!, code = codes[v * 3 + 2]!;
    const t = Math.floor((code % 6) / 3), k = code % 3;
    const tri = code < 6 ? (B * m + A) * 2 + t : m * m * 2 + A * 8 + B * 2 + t;
    const o = (tri * 3 + k) * 3, oc = (tri * 3 + k) * 4, r = v * 10;
    const ax = Math.fround(c.originX + a.positions[o]!), ay = a.positions[o + 1]!, az = Math.fround(c.originZ + a.positions[o + 2]!);
    if (res[r] !== ax || res[r + 1] !== ay || res[r + 2] !== az) bad.add(tri);
    for (let q = 0; q < 3; q++) nrmErr = Math.max(nrmErr, Math.abs(res[r + 3 + q]! - a.normals[o + q]!));
    for (let q = 0; q < 3; q++) colErr = Math.max(colErr, Math.abs(res[r + 6 + q]! - a.colors[oc + q]!));
  }
  // Pass: positions exact, normals and colours within float rounding (review 2026-11-07: a threshold, not just numbers).
  const pass = bad.size === 0 && nrmErr < 1e-5 && colErr * 255 < 0.01;
  return { lod, triangles: codes.length / 9, posDiffTris: bad.size, maxNormalErr: nrmErr, maxColorErr255: colErr * 255, pass };
}

/** Water: GPU patch vs reference water triangles. Wet blocks must match exactly; dry blocks must be degenerate. */
export function waterParity(gl: WebGL2RenderingContext, c: ChunkData, lod: number, refChunk: ChunkData = c, tile?: ChunkTile, seaLevel = 0,
  atlas3 = false) {
  const codes = buildWaterPatchPositions(c.cells, lod);
  const res = runPatch(gl, c, codes, true, lod, tile, seaLevel, atlas3);
  const ref = buildWaterPositions(refChunk, lod, seaLevel); // wet blocks only, in (J, I) order, 6 vertices each
  const blocks = codes.length / 18;
  let refBlock = 0, wetBlocks = 0, badBlocks = 0, notDegenerate = 0;
  for (let b = 0; b < blocks; b++) {
    const r0 = b * 6 * 10;
    let degenerate = true;
    for (let v = 1; v < 6 && degenerate; v++) {
      for (let q = 0; q < 3; q++) if (res[r0 + v * 10 + q] !== res[r0 + q]) degenerate = false;
    }
    if (degenerate) continue;
    wetBlocks++;
    if (!ref || refBlock * 18 >= ref.length) {
      notDegenerate++;
      continue;
    }
    let ok = true;
    for (let v = 0; v < 6; v++) {
      const o = (refBlock * 6 + v) * 3, r = r0 + v * 10;
      if (res[r] !== Math.fround(c.originX + ref[o]!) || res[r + 1] !== ref[o + 1] || res[r + 2] !== Math.fround(c.originZ + ref[o + 2]!)) ok = false;
    }
    if (!ok) badBlocks++;
    refBlock++;
  }
  const refBlocks = ref ? ref.length / 18 : 0;
  return { lod, blocks, wetBlocks, refBlocks, badBlocks, extraBlocks: notDegenerate, missingBlocks: refBlocks - refBlock };
}

/** The tile at `lod` derived through every intermediate LOD (0 → 1 → … → lod), as a chunk drifting away gets it. */
export function chainedTile(c: ChunkData, lod: number): ChunkTile {
  let t = fullTile(c);
  for (let k = 1; k <= lod; k++) t = downsample(t, k);
  return t;
}
