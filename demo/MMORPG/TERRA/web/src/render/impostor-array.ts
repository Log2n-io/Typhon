// One instanced impostor for a whole colour family (ASSET revision 30): ASSET's reference impostor shader (the reader's
// createImpostor, registered in Babylon's ShaderStore) with two changes derived from its own sources at runtime, so it
// stays in step with ASSET's shader:
//  - a per-instance float attribute `impLayer` (thin-instance buffer) carried to the fragment shader;
//  - the albedo sampled from the family's sampler2DArray at that layer (the normal atlas is shared and stays a 2D texture).
// Uniforms, lighting and the dithered fade band are the reference's.
// Both variants (the family array and the single-asset impostor, createFoggedImpostor) also take TERRA's sky fog
// (render/sky.ts terraFogMix, the function the terrain and the Standard/PBR props use): ASSET's own createImpostor has no
// fog, and its trees stayed opaque on hill crests the terrain had already melted into the sky (mmo-main bug, 2026-11-07).

import {
  type BaseTexture, Color3, Constants, DirectionalLight, HemisphericLight, Mesh, type Scene, ShaderMaterial, ShaderStore, Texture, Vector2,
  Vector3, VertexData,
} from '@babylonjs/core';
import type { AssetCatalogue, Descriptor } from '@mmorpg/asset';
import { createImpostor, enableAlphaToCoverage } from '@mmorpg/asset/babylon';
import { bindSky, SKY_FOG_GLSL, SKY_FOG_ON, SKY_UNIFORM_DECL, SKY_UNIFORMS } from './sky';

const BASE = 'mmorpgImpostor';
const NAME = 'terraImpostorArray';
const SINGLE = 'terraImpostorFog';
const GAIN = 0.62; // the reference's lighting gain (ASSET 05-impostors.md)

/** ASSET's impostor shader + the sky fog (both variants), + the per-instance array layer (array variant). */
function registerShaders(): void {
  if (ShaderStore.ShadersStore[`${NAME}VertexShader`]) return;
  const vs = ShaderStore.ShadersStore[`${BASE}VertexShader`];
  const fs = ShaderStore.ShadersStore[`${BASE}FragmentShader`];
  if (!vs || !fs) throw new Error('the ASSET reader impostor shader is not registered');
  // Item 4 (sky fog): the eye → fragment vector in world axes (the view matrix is rigid: its transpose undoes the rotation).
  const vFog = vs
    .replace('void main(void) {', 'varying vec3 vTerraRelW;\nvoid main(void) {')
    .replace('vDist = length(cv);', 'vDist = length(cv);\n  vTerraRelW = transpose(mat3(view)) * (cv + vec3(uv * radius * s, 0.0));');
  const fFog = fs
    .replace('varying float vDist;', `varying float vDist;\nvarying vec3 vTerraRelW;\n${SKY_UNIFORM_DECL}${SKY_FOG_GLSL}`)
    .replace('gl_FragColor = vec4(pow(c, vec3(1.0 / 2.2)), clamp(cov, 0.0, 1.0));',
      SKY_FOG_ON ? 'gl_FragColor = vec4(terraFogMix(pow(c, vec3(1.0 / 2.2)), vTerraRelW), clamp(cov, 0.0, 1.0));'
        : 'gl_FragColor = vec4(pow(c, vec3(1.0 / 2.2)), clamp(cov, 0.0, 1.0));');
  const v = vFog
    .replace('attribute vec2 uv;', 'attribute vec2 uv;\nattribute float impLayer;\nvarying float vLayer;')
    .replace('void main(void) {', 'void main(void) {\n  vLayer = impLayer;');
  const f = fFog
    .replace('uniform sampler2D albedoTex;', 'uniform highp sampler2DArray albedoTex;\nvarying float vLayer;')
    .replace(/texture2D\(albedoTex, (vUv[01])\)/g, 'texture(albedoTex, vec3($1, vLayer))');
  if (vFog === vs || fFog === fs || v === vFog || f === fFog || !f.includes('sampler2DArray') || !f.includes('vec3(vUv0, vLayer)')
    || !vFog.includes('vTerraRelW =') || (SKY_FOG_ON && !fFog.includes('terraFogMix(pow('))) {
    throw new Error('the ASSET reader impostor shader changed: the TERRA variants could not be derived');
  }
  ShaderStore.ShadersStore[`${NAME}VertexShader`] = v;
  ShaderStore.ShadersStore[`${NAME}FragmentShader`] = f;
  ShaderStore.ShadersStore[`${SINGLE}VertexShader`] = vFog;
  ShaderStore.ShadersStore[`${SINGLE}FragmentShader`] = fFog;
}

export interface ArrayImpostor {
  readonly mesh: Mesh;
  readonly material: ShaderMaterial;
  setFadeBand(startM: number, endM: number): void;
}

/**
 * The family impostor of `base` (its descriptor gives the grid, centre and radius; every variant shares them: identical
 * geometry, verified by ASSET). `albedo` is the family's array (reader loadImpostorArray), `normalFile` its shared normal.
 */
export function createArrayImpostor(scene: Scene, catalogue: AssetCatalogue, base: Descriptor, albedo: BaseTexture, normalFile: string): ArrayImpostor | null {
  return build(scene, catalogue, base, albedo, normalFile, true);
}

/**
 * The impostor of one asset without a family array: ASSET's createImpostor with TERRA's sky fog (same uniforms, lighting,
 * fade band and alpha-to-coverage as the reader's), so it fogs exactly like the terrain behind it.
 */
export function createFoggedImpostor(scene: Scene, catalogue: AssetCatalogue, desc: Descriptor): ArrayImpostor | null {
  const imp = desc.impostor;
  if (!imp) return null;
  const albedo = new Texture(catalogue.url(imp.albedo), scene, false, false, Texture.TRILINEAR_SAMPLINGMODE);
  albedo.wrapU = albedo.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
  return build(scene, catalogue, desc, albedo, imp.normal, false);
}

function build(scene: Scene, catalogue: AssetCatalogue, base: Descriptor, albedo: BaseTexture, normalFile: string, array: boolean): ArrayImpostor | null {
  const imp = base.impostor;
  if (!imp) return null;
  if (!ShaderStore.ShadersStore[`${BASE}VertexShader`]) createImpostor(scene, catalogue, base)?.mesh.dispose(); // registers ASSET's shader
  registerShaders();
  const [cx, cy, cz] = imp.center;
  const r = imp.radius;
  const mesh = new Mesh(`${base.id}:${array ? 'impostor_array' : 'impostor'}`, scene);
  const vd = new VertexData();
  vd.positions = [cx - r, cy - r, cz - r, cx + r, cy - r, cz + r, cx + r, cy + r, cz - r, cx - r, cy + r, cz + r];
  vd.uvs = [-1, -1, 1, -1, 1, 1, -1, 1];
  vd.indices = [0, 1, 2, 0, 2, 3];
  vd.applyToMesh(mesh);
  const material = new ShaderMaterial(`${base.id}:${array ? 'impostor_array' : 'impostor'}`, scene, array ? NAME : SINGLE, {
    attributes: array ? ['position', 'uv', 'impLayer'] : ['position', 'uv'],
    uniforms: ['world', 'view', 'projection', 'center', 'radius', 'grid', 'yaws', 'elevSplit', 'sunDirV', 'sunColor', 'upV', 'skyColor',
      'groundColor', 'fadeStart', 'fadeEnd', 'gain', ...SKY_UNIFORMS],
    samplers: ['albedoTex', 'normalTex'],
    needAlphaTesting: true,
  });
  const normal = new Texture(catalogue.url(normalFile), scene, false, false, Texture.TRILINEAR_SAMPLINGMODE);
  normal.wrapU = normal.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
  material.setTexture('albedoTex', albedo);
  material.setTexture('normalTex', normal);
  material.setVector3('center', new Vector3(cx, cy, cz));
  material.setFloat('radius', r);
  material.setVector2('grid', new Vector2(imp.grid[0], imp.grid[1]));
  material.setFloat('yaws', imp.yaws);
  const e = imp.elevations_deg;
  material.setVector2('elevSplit', new Vector2(e.length > 1 ? (e[0]! + e[1]!) / 2 : 90, imp.top ? 65 : 91));
  material.backFaceCulling = false;
  let fade = [0, 0];
  material.onBindObservable.add(() => {
    const view = scene.getViewMatrix();
    const sun = scene.lights.find((l) => l instanceof DirectionalLight && l.isEnabled()) as DirectionalLight | undefined;
    const hemi = scene.lights.find((l) => l instanceof HemisphericLight && l.isEnabled()) as HemisphericLight | undefined;
    const effect = material.getEffect();
    const dirW = sun ? sun.direction.normalizeToNew() : new Vector3(0, -1, 0);
    effect.setVector3('sunDirV', Vector3.TransformNormal(dirW, view).normalize());
    effect.setColor3('sunColor', sun ? sun.diffuse.scale(sun.intensity) : Color3.Black());
    effect.setVector3('upV', Vector3.TransformNormal(hemi ? hemi.direction : Vector3.Up(), view).normalize());
    effect.setColor3('skyColor', hemi ? hemi.diffuse.scale(hemi.intensity) : new Color3(0.3, 0.3, 0.3));
    effect.setColor3('groundColor', hemi ? hemi.groundColor.scale(hemi.intensity) : new Color3(0.1, 0.1, 0.1));
    effect.setFloat('fadeStart', fade[0]!);
    effect.setFloat('fadeEnd', fade[1]!);
    effect.setFloat('gain', GAIN);
    bindSky(effect);
  });
  mesh.material = material;
  if (!array) enableAlphaToCoverage(mesh, material); // as the reader's createImpostor does
  return {
    mesh,
    material,
    setFadeBand(startM: number, endM: number) {
      fade = [startM, endM];
    },
  };
}
