/**
 * Impostors (doc/design/ASSET/05-impostors.md, ASSET_FORMAT §5.3): the reference implementation of the far level of a
 * curated tree. RENDR takes it over when it exists; until then ASSET owns it and TERRA consumes it.
 *
 * One quad per instance (thin instances or regular instances of the returned mesh), facing the camera plane. The
 * vertex shader finds the direction the camera sees the instance from, in the instance's own frame, picks the view
 * row by elevation (0° / 40° / top) and blends the two nearest yaws. The fragment shader alpha-tests the coverage
 * (mips preserve it), relights the albedo with the view-space normal atlas from the scene's first directional and
 * hemispheric lights, and dithers the impostor in over a fade band so the switch from the last mesh level does not pop.
 * No shadows: the impostor is not added to shadow generators (documented limitation).
 */
import { Constants } from '@babylonjs/core/Engines/constants';
import { ShaderStore } from '@babylonjs/core/Engines/shaderStore';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { ShaderMaterial } from '@babylonjs/core/Materials/shaderMaterial';
import '@babylonjs/core/Engines/Extensions/engine.alphaToCoverage';
import '@babylonjs/core/Materials/Textures/Loaders/ktxTextureLoader';
import { Texture } from '@babylonjs/core/Materials/Textures/texture';
import { Color3 } from '@babylonjs/core/Maths/math.color';
import { Vector2, Vector3 } from '@babylonjs/core/Maths/math.vector';
import { Mesh } from '@babylonjs/core/Meshes/mesh';
import { VertexData } from '@babylonjs/core/Meshes/mesh.vertexData';
import '@babylonjs/core/Shaders/ShadersInclude/instancesDeclaration';
import '@babylonjs/core/Shaders/ShadersInclude/instancesVertex';
import type { Scene } from '@babylonjs/core/scene';
import type { AssetCatalogue, Descriptor } from './catalogue';

const NAME = 'mmorpgImpostor';
/**
 * Linear factor bringing the reference shader's lambert + hemispheric response to the glTF PBR meshes' brightness under
 * a directional (1.6) + hemispheric (0.7) light rig, fitted on screen (05-impostors.md, pop measurement). Lighting
 * parity is RENDR's to own when it replaces this shader.
 */
const DEFAULT_GAIN = 0.62;

ShaderStore.ShadersStore[`${NAME}VertexShader`] = `
precision highp float;
attribute vec3 position;
attribute vec2 uv;
uniform mat4 view;
uniform mat4 projection;
uniform vec3 center;
uniform float radius;
uniform vec2 grid;
uniform float yaws;
uniform vec2 elevSplit;
#include<instancesDeclaration>
varying vec2 vUv0;
varying vec2 vUv1;
varying float vBlend;
varying float vDist;
void main(void) {
#include<instancesVertex>
  vec4 cw = finalWorld * vec4(center, 1.0);
  vec3 cv = (view * cw).xyz;
  float s = length(finalWorld[0].xyz);
  mat3 r = mat3(view) * mat3(finalWorld) / s;
  vec3 toCamL = transpose(r) * normalize(-cv);
  float elev = degrees(asin(clamp(toCamL.y, -1.0, 1.0)));
  float yaw = degrees(atan(toCamL.x, toCamL.z));
  if (yaw < 0.0) yaw += 360.0;
  float row = 0.0; float c0 = 0.0; float c1 = 0.0; float b = 0.0;
  if (elev >= elevSplit.y) {
    row = grid.y - 1.0;
  } else {
    row = elev >= elevSplit.x ? 1.0 : 0.0;
    float f = yaw / (360.0 / yaws);
    c0 = mod(floor(f), yaws); b = fract(f); c1 = mod(c0 + 1.0, yaws);
  }
  vec2 local = vec2((uv.x + 1.0) * 0.5, 1.0 - (uv.y + 1.0) * 0.5);
  vUv0 = vec2((c0 + local.x) / grid.x, (row + local.y) / grid.y);
  vUv1 = vec2((c1 + local.x) / grid.x, (row + local.y) / grid.y);
  vBlend = b;
  vDist = length(cv);
  gl_Position = projection * vec4(cv + vec3(uv * radius * s, 0.0), 1.0);
}`;

ShaderStore.ShadersStore[`${NAME}FragmentShader`] = `
precision highp float;
uniform sampler2D albedoTex;
uniform sampler2D normalTex;
uniform vec3 sunDirV;
uniform vec3 sunColor;
uniform vec3 upV;
uniform vec3 skyColor;
uniform vec3 groundColor;
uniform float fadeStart;
uniform float fadeEnd;
uniform float gain;
varying vec2 vUv0;
varying vec2 vUv1;
varying float vBlend;
varying float vDist;
// The KTX2 albedo is sRGB-encoded and comes back encoded (Babylon keeps it in gamma space): decode before lighting.
// A shader derived for the ARRAY paths (loadImpostorArray, createImpostorAtlases) must NOT: those store SRGB8_ALPHA8_*,
// so the GPU already returns linear (decoding twice darkened TERRA's impostors ~10-20 %, mmo-terra 2026-11-07).
vec3 toLinear(vec3 c) { return pow(c, vec3(2.2)); }
void main(void) {
  vec4 a = mix(texture2D(albedoTex, vUv0), texture2D(albedoTex, vUv1), vBlend);
  float fade = clamp((vDist - fadeStart) / max(fadeEnd - fadeStart, 1e-3), 0.0, 1.0);
  float dither = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
  if (dither > fade) discard;
  // Revision 40 (TERRA's distant shimmer): alpha sharpened around the 0.5 cutoff to a ~1 px edge, written as coverage:
  // with alpha-to-coverage + MSAA (enableAlphaToCoverage) the edge is antialiased instead of a per-pixel coin flip.
  float cov = (a.a - 0.5) / max(fwidth(a.a), 1e-4) + 0.5;
  if (cov <= 0.0) discard;
  vec3 n = normalize(mix(texture2D(normalTex, vUv0).xyz, texture2D(normalTex, vUv1).xyz, vBlend) * 2.0 - 1.0);
  float ndl = max(dot(n, -sunDirV), 0.0);
  vec3 hemi = mix(groundColor, skyColor, dot(n, upV) * 0.5 + 0.5);
  vec3 c = toLinear(a.rgb) * (sunColor * ndl + hemi) * gain;
  gl_FragColor = vec4(pow(c, vec3(1.0 / 2.2)), clamp(cov, 0.0, 1.0));
}`;

/**
 * Revision 40: alpha-to-coverage around this mesh's draws (on at the material's bind, off after the mesh renders), so
 * the impostor shader's coverage output antialiases foliage edges under MSAA (the engine created with antialias). Use it
 * for any material derived from the impostor shader (TERRA's array variant too). Without MSAA it degrades to the
 * plain cutoff.
 */
export function enableAlphaToCoverage(mesh: Mesh, material: ShaderMaterial): void {
  const engine = mesh.getScene().getEngine() as unknown as { setAlphaToCoverage?: (on: boolean) => void };
  if (typeof engine.setAlphaToCoverage !== 'function') throw new Error('enableAlphaToCoverage: engine extension missing');
  material.onBindObservable.add(() => engine.setAlphaToCoverage!(true));
  mesh.onAfterRenderObservable.add(() => engine.setAlphaToCoverage!(false));
}

export interface Impostor {
  readonly mesh: Mesh;
  readonly material: ShaderMaterial;
  /** Distance from which the impostor may replace the last mesh level (same pixel rule as the mesh levels). */
  readonly switchM: number;
  /** Sets the dithered fade-in band, metres from the camera (default: switchM to switchM × 1.15). */
  setFadeBand(startM: number, endM: number): void;
  /** Linear brightness factor matching the meshes' PBR response under the scene's lights (default: measured, see 05-impostors.md). */
  setGain(value: number): void;
}

/** The descriptor's impostor block (ASSET_FORMAT §5.3). */
export type ImpostorBlock = NonNullable<Descriptor['impostor']>;

/**
 * Builds the impostor of a curated asset: a 4-vertex quad mesh (bounds = the asset's bounding sphere box, so culling
 * and thin-instance bounds are right) with the impostor ShaderMaterial. Instance it like any mesh; the shader handles
 * thin instances. Returns null when the descriptor has no impostor.
 *
 * Two things the consumer owns (ASSET_FORMAT revision 53): the shader has no fog hook (derive your own shader, as
 * TERRA's `terraFogMix` does, to fog impostors), and it writes alpha-to-coverage into alpha, so create the Engine with
 * `alpha: false` (on an alpha canvas the browser composites the soft edges over the page as light halos).
 */
export function createImpostor(scene: Scene, catalogue: AssetCatalogue, descriptor: Descriptor, pixelsFactor = 935,
  thresholdPx = 1): Impostor | null {
  const imp = descriptor.impostor;
  const level = descriptor.render.lods.find((l) => l.kind === 'impostor');
  if (!imp || !level) return null;
  const [cx, cy, cz] = imp.center;
  const r = imp.radius;
  const mesh = new Mesh(`${descriptor.id}:impostor`, scene);
  const vd = new VertexData();
  // Corners alternate in z so the AABB spans the whole bounding cube.
  vd.positions = [cx - r, cy - r, cz - r, cx + r, cy - r, cz + r, cx + r, cy + r, cz - r, cx - r, cy + r, cz + r];
  vd.uvs = [-1, -1, 1, -1, 1, 1, -1, 1];
  vd.indices = [0, 1, 2, 0, 2, 3];
  vd.applyToMesh(mesh);
  const material = new ShaderMaterial(`${descriptor.id}:impostor`, scene, NAME, {
    attributes: ['position', 'uv'],
    uniforms: ['world', 'view', 'projection', 'center', 'radius', 'grid', 'yaws', 'elevSplit', 'sunDirV', 'sunColor',
      'upV', 'skyColor', 'groundColor', 'fadeStart', 'fadeEnd', 'gain'],
    samplers: ['albedoTex', 'normalTex'],
    needAlphaTesting: true,
  });
  const albedo = new Texture(catalogue.url(imp.albedo), scene, false, false, Texture.TRILINEAR_SAMPLINGMODE);
  const normal = new Texture(catalogue.url(imp.normal), scene, false, false, Texture.TRILINEAR_SAMPLINGMODE);
  for (const t of [albedo, normal]) {
    t.wrapU = t.wrapV = Constants.TEXTURE_CLAMP_ADDRESSMODE;
  }
  material.setTexture('albedoTex', albedo);
  material.setTexture('normalTex', normal);
  material.setVector3('center', new Vector3(cx, cy, cz));
  material.setFloat('radius', r);
  material.setVector2('grid', new Vector2(imp.grid[0], imp.grid[1]));
  material.setFloat('yaws', imp.yaws);
  const e = imp.elevations_deg;
  material.setVector2('elevSplit', new Vector2(e.length > 1 ? (e[0]! + e[1]!) / 2 : 90, imp.top ? 65 : 91));
  material.backFaceCulling = false;
  const switchM = (level.error_m * pixelsFactor) / thresholdPx;
  let fade = [switchM, switchM * 1.15];
  let gain = DEFAULT_GAIN;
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
    effect.setFloat('gain', gain);
  });
  mesh.material = material;
  enableAlphaToCoverage(mesh, material);
  return {
    mesh,
    material,
    switchM,
    setFadeBand(startM: number, endM: number) {
      fade = [startM, endM];
    },
    setGain(value: number) {
      gain = value;
    },
  };
}
