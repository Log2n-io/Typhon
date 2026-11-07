/**
 * Character texture arrays check (A4d): loads both arrays through the reader's `loadCharacterArrays` and draws every
 * layer on a quad with a `sampler2DArray` shader, labelled with its file. `?lod=<n>` forces a mip level (textureLod).
 * `window.__arrays` = {ready, arrays: [{key, format, gpuBytes, maxMip, layers}], glError}.
 */
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { Effect } from '@babylonjs/core/Materials/effect';
import { ShaderMaterial } from '@babylonjs/core/Materials/shaderMaterial';
import { Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { CreatePlane } from '@babylonjs/core/Meshes/Builders/planeBuilder';
import { Scene } from '@babylonjs/core/scene';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadCharacterArrays, loadImpostorArray } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const lod = params.get('lod');
const canvas = document.getElementById('c') as HTMLCanvasElement;
const engine = new Engine(canvas, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.15, 0.15, 0.17, 1);
const camera = new ArcRotateCamera('cam', Math.PI / 2, Math.PI / 2, 30, Vector3.Zero(), scene);
camera.mode = ArcRotateCamera.ORTHOGRAPHIC_CAMERA;
const state = { ready: false, arrays: [] as unknown[], glError: 0 };
(window as unknown as { __arrays: typeof state }).__arrays = state;

Effect.ShadersStore['layerVertexShader'] = `precision highp float;
attribute vec3 position; attribute vec2 uv; uniform mat4 worldViewProjection; varying vec2 vUV;
void main() { vUV = uv; gl_Position = worldViewProjection * vec4(position, 1.0); }`;
Effect.ShadersStore['layerFragmentShader'] = `precision highp float; precision highp sampler2DArray;
uniform sampler2DArray layers; uniform float layer; uniform float lod; varying vec2 vUV;
void main() {
  vec2 uv = vec2(vUV.x, 1.0 - vUV.y);
  vec4 c = lod < 0.0 ? texture(layers, vec3(uv, layer)) : textureLod(layers, vec3(uv, layer), lod);
  gl_FragColor = vec4(pow(c.rgb, vec3(1.0 / 2.2)), 1.0); // the sRGB texture decodes to linear: re-encode for display
}`;

AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/').then(async (cat) => {
  const impostorBase = params.get('impostor');
  const arrays = impostorBase
    ? await loadImpostorArray(scene, cat, impostorBase).then((a) => [{ key: impostorBase, layers: cat.impostorArrays.get(impostorBase)!.albedo, texture: a.albedo, format: a.format, gpuBytes: a.gpuBytes, maxMip: -1 }])
    : await loadCharacterArrays(scene, cat);
  const cols = 8;
  let row = 0;
  for (const a of arrays) {
    a.layers.forEach((file, i) => {
      const quad = CreatePlane(`${a.key}:${i}`, { size: 1 }, scene);
      quad.position.set((i % cols) - cols / 2 + 0.5, -(row + Math.floor(i / cols)) * 1.15, 0);
      const mat = new ShaderMaterial(`m${a.key}${i}`, scene, 'layer', { attributes: ['position', 'uv'], uniforms: ['worldViewProjection', 'layer', 'lod'], samplers: ['layers'] });
      mat.setTexture('layers', a.texture);
      mat.setFloat('layer', i);
      mat.setFloat('lod', lod === null ? -1 : Number(lod));
      mat.backFaceCulling = false;
      quad.material = mat;
      void file;
    });
    row += Math.ceil(a.layers.length / cols) + 0.4;
    state.arrays.push({ key: a.key, format: a.format, gpuBytes: a.gpuBytes, maxMip: a.maxMip, layers: a.layers.length });
  }
  camera.orthoLeft = -cols / 2 - 0.2; camera.orthoRight = cols / 2 + 0.2;
  const aspect = engine.getRenderWidth() / engine.getRenderHeight();
  camera.orthoTop = (cols / 2 + 0.2) / aspect; camera.orthoBottom = -(cols / 2 + 0.2) / aspect;
  camera.setTarget(new Vector3(0, -(row * 1.15) / 2 + 0.6, 0));
  camera.alpha = Math.PI / 2; camera.beta = Math.PI / 2; camera.radius = 30;
  scene.render();
  state.glError = (engine as unknown as { _gl: WebGL2RenderingContext })._gl.getError();
  state.ready = true;
}).catch((e: unknown) => { document.getElementById('label')!.textContent = e instanceof Error ? String(e.stack) : String(e); });
engine.runRenderLoop(() => scene.render());
