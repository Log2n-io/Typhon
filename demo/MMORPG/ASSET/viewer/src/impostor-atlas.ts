/**
 * Revision 57 check: every impostor albedo / normal atlas of the catalogue into ONE pair of arrays
 * (createImpostorAtlases), real transcode + upload; reports the format, GPU bytes, GL errors, and draws a strip of
 * layers sampled from the arrays (`?n=` layers shown, default 12). `window.__atlas` = {ready, …}.
 */
import { Engine } from '@babylonjs/core/Engines/engine';
import { ShaderMaterial } from '@babylonjs/core/Materials/shaderMaterial';
import { Effect } from '@babylonjs/core/Materials/effect';
import { Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { CreatePlane } from '@babylonjs/core/Meshes/Builders/planeBuilder';
import { FreeCamera } from '@babylonjs/core/Cameras/freeCamera';
import { Camera } from '@babylonjs/core/Cameras/camera';
import { Scene } from '@babylonjs/core/scene';
import { AssetCatalogue } from '@mmorpg/asset';
import { createImpostorAtlases } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const shown = Number(params.get('n') ?? 12);
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.3, 0.3, 0.35, 1);
const cam = new FreeCamera('cam', new Vector3(0, 0, 5), scene);
cam.setTarget(Vector3.Zero());
cam.mode = Camera.ORTHOGRAPHIC_CAMERA;
const state: Record<string, unknown> = { ready: false };
(window as unknown as { __atlas: typeof state }).__atlas = state;
const label = document.getElementById('label') as HTMLDivElement;

Effect.ShadersStore['atlasVertexShader'] = `precision highp float;
attribute vec3 position; attribute vec2 uv; uniform mat4 worldViewProjection; varying vec2 vUv;
void main() { vUv = uv; gl_Position = worldViewProjection * vec4(position, 1.0); }`;
Effect.ShadersStore['atlasFragmentShader'] = `precision highp float; precision highp sampler2DArray;
uniform sampler2DArray albedo; uniform sampler2DArray normal; uniform float layers; varying vec2 vUv;
void main() {
  float row = floor(vUv.y * 2.0);           // top row albedo, bottom row normal
  float col = floor(vUv.x * layers);
  vec2 cell = vec2(fract(vUv.x * layers), fract(vUv.y * 2.0));
  vec4 c = row > 0.5 ? texture(albedo, vec3(cell, col)) : texture(normal, vec3(cell, col));
  gl_FragColor = vec4(mix(vec3(0.15), c.rgb, row > 0.5 ? c.a : 1.0), 1.0);
}`;

(async () => {
  const cat = await AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/');
  const albedo = new Set<string>();
  const normal = new Set<string>();
  for (const id of cat.ids()) {
    const imp = (await cat.descriptor(id)).impostor;
    if (imp) {
      albedo.add(imp.albedo);
      normal.add(imp.normal);
    }
  }
  const t0 = performance.now();
  const atl = createImpostorAtlases(scene, cat, { albedoLayers: albedo.size, normalLayers: normal.size });
  await Promise.all([...[...albedo].map((f) => atl.albedo.add(f)), ...[...normal].map((f) => atl.normal.add(f))]);
  const gl = (engine as unknown as { _gl: WebGL2RenderingContext })._gl;
  Object.assign(state, {
    albedoLayers: atl.albedo.used, normalLayers: atl.normal.used, albedoFormat: atl.albedo.format,
    normalFormat: atl.normal.format, gpuMB: +(atl.gpuBytes / 1048576).toFixed(1), ms: Math.round(performance.now() - t0),
    glError: gl.getError(),
  });
  const n = Math.min(shown, atl.albedo.used, atl.normal.used);
  const plane = CreatePlane('p', { width: 9.6, height: 9.6 * (2 * 192) / (n * 512) }, scene);
  const ortho = 5;
  cam.orthoLeft = -ortho; cam.orthoRight = ortho;
  cam.orthoTop = ortho * engine.getRenderHeight() / engine.getRenderWidth(); cam.orthoBottom = -cam.orthoTop;
  const mat = new ShaderMaterial('m', scene, 'atlas', { attributes: ['position', 'uv'], uniforms: ['worldViewProjection', 'layers'], samplers: ['albedo', 'normal'] });
  mat.setTexture('albedo', atl.albedo.texture);
  mat.setTexture('normal', atl.normal.texture);
  mat.setFloat('layers', n);
  mat.backFaceCulling = false;
  plane.material = mat;
  label.textContent = JSON.stringify(state);
  engine.runRenderLoop(() => scene.render());
  scene.executeWhenReady(() => setTimeout(() => { state.glErrorAfterDraw = gl.getError(); state.ready = true; label.textContent = JSON.stringify(state); }, 500));
})().catch((e) => {
  state.ready = String(e);
  label.textContent = String(e);
});
