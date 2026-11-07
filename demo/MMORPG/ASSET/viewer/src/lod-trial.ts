/**
 * LOD trial (doc/design/ASSET/04-lods.md): simplified levels side by side, to check silhouettes and palette colours
 * (a vertex moved across a palette cell shows the wrong colour). Rows = models, columns = raw, then each error bound.
 * Files come from public/trial/lods (built by hand from measure_lods.py's settings), not from the catalogue: a dev tool.
 * `?mode=sp|strict`.
 */
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { LoadAssetContainerAsync } from '@babylonjs/core/Loading/sceneLoader';
import { MeshoptCompression } from '@babylonjs/core/Meshes/Compression/meshoptCompression';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';

const params = new URLSearchParams(location.search);
const mode = params.get('mode') ?? 'strict';
const knight = mode === 'knight';
const models = knight ? ['knight'] : ['kk.forest.tree_1_a.color1-2', 'kk.forest.tree_4_a.color1-2', 'kk.forest.rock_1_j.color1-2'];
const columns = knight ? ['raw', '1600', '1370sp', '470'] : ['raw', `${mode}_0.02`, `${mode}_0.05`, `${mode}_0.1`];

registerBuiltInLoaders();
MeshoptCompression.Configuration = { decoder: { url: new URL('/vendor/babylon-9.26.2/meshopt_decoder.js', location.href).href } };
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.16, 0.18, 0.22, 1);
const camera = new ArcRotateCamera('cam', Math.PI / 2, Math.PI / 2.3, 22, new Vector3(9, 2.5, -6), scene);
camera.attachControl(true);
new HemisphericLight('sky', new Vector3(0, 1, 0), scene).intensity = 0.7;
new DirectionalLight('sun', new Vector3(-0.5, -1, -0.3), scene).intensity = 1.6;

(async () => {
  for (const [row, m] of models.entries()) {
    for (const [col, c] of columns.entries()) {
      const container = await LoadAssetContainerAsync(`/trial/lods/${m}_${c}.glb`, scene);
      container.addAllToScene();
      const root = new TransformNode(`${m}_${c}`, scene);
      for (const n of container.rootNodes) n.parent = root;
      root.position.set(col * (knight ? 3 : 6), 0, -row * 6);
    }
  }
  document.getElementById('label')!.textContent = `mode ${mode} · columns: ${columns.join('  ')}`;
  (window as unknown as { __ready: boolean }).__ready = true;
})();
engine.runRenderLoop(() => scene.render());
window.addEventListener('resize', () => engine.resize());
