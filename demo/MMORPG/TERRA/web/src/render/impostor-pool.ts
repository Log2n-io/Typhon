// Every impostor in ONE draw (item 2): one quad mesh, thin-instanced, over ONE albedo and ONE normal 2D-array texture.
//  - Catalogue 72 (`impostor_layout`, revision 57): every impostor has grid 8×3, 8 yaws, elevations 0/40 + top and
//    512×192 atlases; only centre and radius differ. Per instance: the matrix and the albedo layer (17 floats, as the old
//    family path; 307k instances in the 1.5 km vista). Per asset (indexed by its albedo layer, one per colour variant): a
//    table texture with centre, radius, normal layer and impostor error.
//  - Layers are filled on demand (ASSET reader createImpostorAtlases, revision 57) in BLOCKS of BLOCK_ALBEDO albedo /
//    BLOCK_NORMAL normal layers: seed 1 needs 742 albedo + 112 normal layers (~112 MB at once, and WebGL2 guarantees only
//    256 layers per array), so a new block (one more draw) opens only when the current one is full: memory follows what
//    is seen. ImpostorPools manages the blocks.
//  - Shader: ASSET's impostor shader with uniforms center / radius / fade turned into per-instance attributes, the two
//    samplers into sampler2DArray, TERRA's sky fog, and alpha-to-coverage (ASSET revision 40; the old family path lacked it).
//  - Fade band per instance: [errorM × perErr, ×1.15] (the reader's default band), perErr uniform per rebuild.

import { Color3, Constants, DirectionalLight, HemisphericLight, Mesh, RawTexture, type Scene, ShaderMaterial, ShaderStore, Texture,
  Vector3, VertexData } from '@babylonjs/core';
import { type AssetCatalogue, type Descriptor } from '@mmorpg/asset';
import { createImpostor, createImpostorAtlases, enableAlphaToCoverage, type ImpostorAtlases } from '@mmorpg/asset/babylon';
import { bindSky, SKY_FOG_GLSL, SKY_UNIFORM_DECL, SKY_UNIFORMS } from './sky';
import { terraFlags } from './flags';

const BASE = 'mmorpgImpostor';
const NAME = 'terraImpostorPool';
/** The layout every pooled impostor must have (catalogue 71); the shader takes it as constants. */
export const POOL_LAYOUT = { grid: [8, 3] as const, yaws: 8, elevations: [0, 40] as const, top: true, width: 512, height: 192 };
const GAIN = 0.62; // ASSET's DEFAULT_GAIN (same lighting fit as the per-family path)

/** Layers per block (≤ WebGL2's guaranteed 256 per array). */
export const BLOCK_ALBEDO = 256;
export const BLOCK_NORMAL = 128;

/** One asset's impostor in the pool, once its layers are uploaded. */
export interface PooledImpostor {
  state: 'loading' | 'ready' | 'none';
  albedoLayer: number;
  normalLayer: number;
  cx: number;
  cy: number;
  cz: number;
  radius: number;
  /** The impostor level's error, metres (switch distance = errorM × perErr). */
  errorM: number;
  /** The block (ImpostorPools) holding its layers. */
  block: number;
}

/** Whether a descriptor's impostor fits the pool's fixed layout. Pure. */
export function fitsPool(imp: NonNullable<Descriptor['impostor']>): boolean {
  const L = POOL_LAYOUT;
  return imp.grid[0] === L.grid[0] && imp.grid[1] === L.grid[1] && imp.yaws === L.yaws && imp.top === L.top
    && imp.elevations_deg.length === 2 && imp.elevations_deg[0] === L.elevations[0] && imp.elevations_deg[1] === L.elevations[1];
}

/** ASSET's impostor shader → the pooled variant (per-instance shape, layers and fade; arrays; sky fog). */
export function derivePoolShaders(vs: string, fs: string): { v: string; f: string } {
  const L = POOL_LAYOUT;
  const elevSplit = `vec2(${((L.elevations[0] + L.elevations[1]) / 2).toFixed(1)}, ${L.top ? '65.0' : '91.0'})`;
  const v = vs
    .replace('uniform vec3 center;\nuniform float radius;\nuniform vec2 grid;\nuniform float yaws;\nuniform vec2 elevSplit;\n',
      `attribute float impLayer;\nuniform highp sampler2D impTable;\nuniform float perErr;\nvarying vec2 vLayers;\nvarying vec2 vFade;\n`
      + `varying vec3 vTerraRelW;\nconst vec2 grid = vec2(${L.grid[0].toFixed(1)}, ${L.grid[1].toFixed(1)});\nconst float yaws = ${L.yaws.toFixed(1)};\n`
      + `const vec2 elevSplit = ${elevSplit};\n`)
    .replace('void main(void) {\n', 'void main(void) {\n  int li = int(impLayer + 0.5);\n'
      + '  vec4 e0 = texelFetch(impTable, ivec2(li * 2, 0), 0);\n  vec4 e1 = texelFetch(impTable, ivec2(li * 2 + 1, 0), 0);\n'
      + '  vec3 center = e0.xyz;\n  float radius = e0.w;\n  vLayers = vec2(impLayer, e1.x);\n'
      + '  vFade = vec2(e1.y * perErr, e1.y * perErr * 1.15);\n')
    // the eye → fragment vector in world axes, for the sky fog (as the per-family variant)
    .replace('vDist = length(cv);', 'vDist = length(cv);\n  vTerraRelW = transpose(mat3(view)) * (cv + vec3(uv * radius * s, 0.0));');
  const f = fs
    .replace('uniform sampler2D albedoTex;\nuniform sampler2D normalTex;\n',
      'uniform highp sampler2DArray albedoTex;\nuniform highp sampler2DArray normalTex;\nvarying vec2 vLayers;\nvarying vec2 vFade;\n'
      + `varying vec3 vTerraRelW;\n${SKY_UNIFORM_DECL}${SKY_FOG_GLSL}`)
    .replace('uniform float fadeStart;\nuniform float fadeEnd;\n', '')
    .replace('(vDist - fadeStart) / max(fadeEnd - fadeStart, 1e-3)', '(vDist - vFade.x) / max(vFade.y - vFade.x, 1e-3)')
    .replace(/texture2D\(albedoTex, (vUv[01])\)/g, 'texture(albedoTex, vec3($1, vLayers.x))')
    .replace(/texture2D\(normalTex, (vUv[01])\)/g, 'texture(normalTex, vec3($1, vLayers.y))')
    // The arrays are sRGB internal formats: the GPU already decodes on sampling, so ASSET's toLinear (written for a plain,
    // still-encoded Texture) would decode twice (darker, more saturated: the single impostors turned red, and every family
    // impostor had been double-decoded since TERRA's array variant).
    .replace('vec3 c = toLinear(a.rgb) *', 'vec3 c = a.rgb *')
    .replace('gl_FragColor = vec4(pow(c, vec3(1.0 / 2.2)), clamp(cov, 0.0, 1.0));',
      terraFlags.skyFog ? 'gl_FragColor = vec4(terraFogMix(pow(c, vec3(1.0 / 2.2)), vTerraRelW), clamp(cov, 0.0, 1.0));'
        : 'gl_FragColor = vec4(pow(c, vec3(1.0 / 2.2)), clamp(cov, 0.0, 1.0));');
  const ok = v.includes('attribute float impLayer;') && v.includes('vec3 center = e0.xyz;') && v.includes('vTerraRelW =')
    && f.includes('sampler2DArray albedoTex') && !f.includes('texture2D(') && !f.includes('fadeStart') && f.includes('vFade.x')
    && f.includes('vec3 c = a.rgb *')
    && (!terraFlags.skyFog || f.includes('terraFogMix(pow('));
  if (!ok) throw new Error('the ASSET reader impostor shader changed: the TERRA pooled variant could not be derived');
  return { v, f };
}

const F = 16 + 1; // floats per instance: matrix, albedo layer

/** The pooled impostors: entries per asset, one mesh, one draw. */
export class ImpostorPool {
  readonly mesh: Mesh;
  readonly material: ShaderMaterial;
  private readonly atlases: ImpostorAtlases;
  private buf = new Float32Array(16 * 256);
  private layer = new Float32Array(256);
  /** Per albedo layer: (cx, cy, cz, radius), (normal layer, error m, 0, 0). */
  private readonly table: Float32Array;
  private readonly tableTex: RawTexture;
  private perErr = 0;
  count = 0;
  /** Called when an entry's layers are uploaded (the caller rebuilds to draw it). */
  onReady: (() => void) | null = null;

  constructor(scene: Scene, catalogue: AssetCatalogue, anyImpostorDesc: Descriptor, atlases: ImpostorAtlases, name = '') {
    this.atlases = atlases;
    this.table = new Float32Array(atlases.albedo.capacity * 8);
    this.tableTex = RawTexture.CreateRGBATexture(this.table, atlases.albedo.capacity * 2, 1, scene, false, false, Texture.NEAREST_SAMPLINGMODE,
      Constants.TEXTURETYPE_FLOAT);
    if (!ShaderStore.ShadersStore[`${BASE}VertexShader`]) createImpostor(scene, catalogue, anyImpostorDesc)?.mesh.dispose(); // registers ASSET's shader
    if (!ShaderStore.ShadersStore[`${NAME}VertexShader`]) {
      const vs = ShaderStore.ShadersStore[`${BASE}VertexShader`], fs = ShaderStore.ShadersStore[`${BASE}FragmentShader`];
      if (!vs || !fs) throw new Error('the ASSET reader impostor shader is not registered');
      const { v, f } = derivePoolShaders(vs, fs);
      ShaderStore.ShadersStore[`${NAME}VertexShader`] = v;
      ShaderStore.ShadersStore[`${NAME}FragmentShader`] = f;
    }
    const mesh = new Mesh(`impostor_pool${name}`, scene);
    const vd = new VertexData();
    vd.positions = [-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]; // unused by the shader (it builds the quad from centre and radius)
    vd.uvs = [-1, -1, 1, -1, 1, 1, -1, 1];
    vd.indices = [0, 1, 2, 0, 2, 3];
    vd.applyToMesh(mesh);
    const material = new ShaderMaterial(`impostor_pool${name}`, scene, NAME, {
      attributes: ['position', 'uv', 'impLayer'],
      uniforms: ['world', 'view', 'projection', 'perErr', 'sunDirV', 'sunColor', 'upV', 'skyColor', 'groundColor', 'gain', ...SKY_UNIFORMS],
      samplers: ['albedoTex', 'normalTex', 'impTable'],
      needAlphaTesting: true,
    });
    material.setTexture('albedoTex', atlases.albedo.texture);
    material.setTexture('normalTex', atlases.normal.texture);
    material.setTexture('impTable', this.tableTex);
    material.backFaceCulling = false;
    // Lights resolved once (the scene's sun and hemisphere live for the session) and scratch values reused: no search and no
    // allocation per bind (review 2026-11-07).
    const sun = scene.lights.find((l) => l instanceof DirectionalLight) as DirectionalLight | undefined;
    const hemi = scene.lights.find((l) => l instanceof HemisphericLight) as HemisphericLight | undefined;
    const v3 = new Vector3(), v3b = new Vector3(), c3 = new Color3();
    material.onBindObservable.add(() => {
      const view = scene.getViewMatrix();
      const effect = material.getEffect();
      const sunOn = !!sun && sun.isEnabled(), hemiOn = !!hemi && hemi.isEnabled();
      if (sunOn) v3b.copyFrom(sun!.direction).normalize();
      else v3b.set(0, -1, 0);
      effect.setVector3('sunDirV', Vector3.TransformNormalToRef(v3b, view, v3).normalize());
      effect.setColor3('sunColor', sunOn ? sun!.diffuse.scaleToRef(sun!.intensity, c3) : c3.set(0, 0, 0));
      v3b.copyFrom(hemiOn ? hemi!.direction : Vector3.UpReadOnly);
      effect.setVector3('upV', Vector3.TransformNormalToRef(v3b, view, v3).normalize());
      effect.setColor3('skyColor', hemiOn ? hemi!.diffuse.scaleToRef(hemi!.intensity, c3) : c3.set(0.3, 0.3, 0.3));
      effect.setColor3('groundColor', hemiOn ? hemi!.groundColor.scaleToRef(hemi!.intensity, c3) : c3.set(0.1, 0.1, 0.1));
      effect.setFloat('perErr', this.perErr);
      effect.setFloat('gain', GAIN);
      bindSky(effect);
    });
    mesh.material = material;
    enableAlphaToCoverage(mesh, material);
    mesh.isPickable = false;
    mesh.alwaysSelectAsActiveMesh = true;
    mesh.doNotSyncBoundingInfo = true;
    mesh.thinInstanceSetBuffer('matrix', this.buf, 16, false);
    mesh.thinInstanceSetBuffer('impLayer', this.layer, 1, false);
    mesh.thinInstanceCount = 0;
    mesh.setEnabled(false);
    this.mesh = mesh;
    this.material = material;
  }

  /** Whether this block can take an asset with these atlases (each already present, or a free layer for it). */
  canTake(albedoFile: string, normalFile: string): boolean {
    const a = this.atlases.albedo, n = this.atlases.normal;
    return (a.layerOf(albedoFile) !== undefined || a.used < a.capacity) && (n.layerOf(normalFile) !== undefined || n.used < n.capacity);
  }

  get gpuBytes(): number {
    return this.atlases.gpuBytes;
  }

  /**
   * Loads an asset's impostor into this block: `shapeDesc` gives centre, radius and error (the family base's for a colour
   * variant), `albedoFile` / `normalFile` its atlases (canTake first). The entry turns 'ready' once both layers are uploaded.
   */
  load(shapeDesc: Descriptor, albedoFile: string, normalFile: string, block: number): PooledImpostor {
    const e: PooledImpostor = { state: 'loading', albedoLayer: 0, normalLayer: 0, cx: 0, cy: 0, cz: 0, radius: 0, errorM: Infinity, block };
    const imp = shapeDesc.impostor;
    const level = shapeDesc.render.lods.find((l) => l.kind === 'impostor');
    if (!imp || !level) {
      e.state = 'none';
      return e;
    }
    if (!fitsPool(imp)) throw new Error(`${shapeDesc.id}: impostor layout differs from the pool's (grid ${imp.grid.join('×')}, ${imp.yaws} yaws)`);
    [e.cx, e.cy, e.cz] = imp.center;
    e.radius = imp.radius;
    e.errorM = level.error_m;
    void Promise.all([this.atlases.albedo.add(albedoFile), this.atlases.normal.add(normalFile)]).then(([a, n]) => {
      e.albedoLayer = a;
      e.normalLayer = n;
      const o = a * 8, t = this.table;
      t[o] = e.cx; t[o + 1] = e.cy; t[o + 2] = e.cz; t[o + 3] = e.radius;
      t[o + 4] = n; t[o + 5] = e.errorM;
      this.tableTex.update(t);
      e.state = 'ready';
      this.onReady?.();
    }, (err: unknown) => {
      e.state = 'none';
      console.warn(`[TERRA] impostor ${shapeDesc.id}: ${String(err)}`);
    });
    return e;
  }

  /** Starts a rebuild: no instances; `perErr` = pixels factor / threshold (switch distance = errorM × perErr). */
  begin(perErr: number): void {
    this.count = 0;
    this.perErr = perErr;
  }

  /** Appends one instance: row-major S · R_y · T, translation relative to the flush origin. */
  put(e: PooledImpostor, x: number, y: number, z: number, cy: number, sn: number, s: number): void {
    if (this.count >= this.layer.length) this.grow();
    const i = this.count, at = i * 16, b = this.buf;
    b[at] = s * cy; b[at + 1] = 0; b[at + 2] = -s * sn; b[at + 3] = 0;
    b[at + 4] = 0; b[at + 5] = s; b[at + 6] = 0; b[at + 7] = 0;
    b[at + 8] = s * sn; b[at + 9] = 0; b[at + 10] = s * cy; b[at + 11] = 0;
    b[at + 12] = x; b[at + 13] = y; b[at + 14] = z; b[at + 15] = 1;
    this.layer[i] = e.albedoLayer;
    this.count++;
  }

  private grow(): void {
    const n = this.layer.length * 2;
    const g = (a: Float32Array, k: number): Float32Array<ArrayBuffer> => {
      const out = new Float32Array(n * k);
      out.set(a);
      return out;
    };
    this.buf = g(this.buf, 16);
    this.layer = g(this.layer, 1);
    this.mesh.thinInstanceSetBuffer('matrix', this.buf, 16, false);
    this.mesh.thinInstanceSetBuffer('impLayer', this.layer, 1, false);
  }

  /** Uploads the instances; the mesh sits at (ox, 0, oz). Returns the draws (0 or 1). */
  flush(ox: number, oz: number): number {
    const m = this.mesh, n = this.count;
    m.position.set(ox, 0, oz);
    m.thinInstanceCount = n; // count first: the update uploads thinInstanceCount matrices (prop-layer review)
    if (n > 0) {
      m.thinInstanceBufferUpdated('matrix');
      m.thinInstancePartialBufferUpdate('impLayer', this.layer.subarray(0, n), 0);
    }
    m.setEnabled(n > 0);
    return n > 0 ? 1 : 0;
  }

  dispose(): void {
    this.mesh.dispose(false, true);
    this.tableTex.dispose();
    this.atlases.dispose();
  }
}

/** Floats per pooled instance (matrix 16, albedo layer 1). */
export const POOL_FLOATS_PER_INSTANCE = F;

/** The blocks: an asset's impostor goes to the first block that can take it; a new block opens when none can. */
export class ImpostorPools {
  private readonly blocks: ImpostorPool[] = [];
  private readonly scene: Scene;
  private readonly catalogue: AssetCatalogue;
  private readonly albedoCap: number;
  private readonly normalCap: number;
  /** Called when an entry's layers are uploaded. */
  onReady: (() => void) | null = null;

  constructor(scene: Scene, catalogue: AssetCatalogue) {
    const lay = catalogue.impostorLayout;
    const L = POOL_LAYOUT;
    if (!lay || lay.width !== L.width || lay.height !== L.height || lay.grid[0] !== L.grid[0] || lay.grid[1] !== L.grid[1]
      || lay.yaws !== L.yaws || lay.top !== L.top || lay.elevations_deg[0] !== L.elevations[0] || lay.elevations_deg[1] !== L.elevations[1]) {
      throw new Error(`catalogue ${catalogue.version}: impostor_layout differs from TERRA's pooled shader (${JSON.stringify(lay)})`);
    }
    this.scene = scene;
    this.catalogue = catalogue;
    const gl = (scene.getEngine() as unknown as { _gl?: WebGL2RenderingContext })._gl;
    const max = gl ? (gl.getParameter(gl.MAX_ARRAY_TEXTURE_LAYERS) as number) : 256;
    if (!gl) console.warn('[TERRA] impostor pool: no WebGL2 context found, assuming 256 array layers (WebGL2 minimum)');
    this.albedoCap = Math.min(BLOCK_ALBEDO, max);
    this.normalCap = Math.min(BLOCK_NORMAL, max);
  }

  /** Starts loading an asset's impostor into a block (see ImpostorPool.load). */
  load(shapeDesc: Descriptor, albedoFile: string, normalFile: string): PooledImpostor {
    let b = this.blocks.findIndex((p) => p.canTake(albedoFile, normalFile));
    if (b < 0) {
      const atl = createImpostorAtlases(this.scene, this.catalogue, { albedoLayers: this.albedoCap, normalLayers: this.normalCap });
      const pool = new ImpostorPool(this.scene, this.catalogue, shapeDesc, atl, `:${this.blocks.length}`);
      pool.onReady = () => this.onReady?.();
      this.blocks.push(pool);
      b = this.blocks.length - 1;
    }
    return this.blocks[b]!.load(shapeDesc, albedoFile, normalFile, b);
  }

  begin(perErr: number): void {
    for (const p of this.blocks) p.begin(perErr);
  }

  dispose(): void {
    for (const p of this.blocks) p.dispose();
    this.blocks.length = 0;
    this.onReady = null;
  }

  put(e: PooledImpostor, x: number, y: number, z: number, cy: number, sn: number, s: number): void {
    this.blocks[e.block]!.put(e, x, y, z, cy, sn, s);
  }

  /** Uploads every block; returns the draws (one per block with instances). */
  flush(ox: number, oz: number): number {
    let d = 0;
    for (const p of this.blocks) d += p.flush(ox, oz);
    return d;
  }

  get blockCount(): number {
    return this.blocks.length;
  }

  /** GPU bytes of every block's arrays (allocated at full capacity at each block's first layer). */
  get gpuBytes(): number {
    let n = 0;
    for (const p of this.blocks) n += p.gpuBytes;
    return n;
  }
}
