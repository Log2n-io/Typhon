/**
 * Impostor quality at distance (TERRA's shimmer, mmo-main 2026-11-07): a 7 x 7 stand of one tree's impostor, seen
 * with TERRA's camera (vertical FOV 0.8 rad) from `?dist=` metres at `?elev=` degrees over a grass-coloured ground.
 * `?id=<tree id>`, `?assets=<catalogue url>`. `window.__imp.shot(jx, jy)` renders one frame with the camera target
 * jittered by (jx, jy) PIXELS (sub-pixel jitter = the motion that makes alpha-tested foliage shimmer).
 */
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { StandardMaterial } from '@babylonjs/core/Materials/standardMaterial';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { CreateGround } from '@babylonjs/core/Meshes/Builders/groundBuilder';
import '@babylonjs/core/Meshes/instancedMesh';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { createImpostor } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const id = params.get('id') ?? 'kk.forest.tree_1_a.color1';
const dist = Number(params.get('dist') ?? 300);
const elev = Number(params.get('elev') ?? 8);
const FOV = 0.8;

registerBuiltInLoaders();
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.56, 0.69, 0.82, 1);
const target = new Vector3(0, 3, 0);
const camera = new ArcRotateCamera('cam', Math.PI / 2, Math.PI / 2 - (elev * Math.PI) / 180, dist, target.clone(), scene);
camera.fov = FOV;
camera.minZ = 1;
camera.maxZ = 5000;
const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.7;
hemi.groundColor = new Color3(0.25, 0.22, 0.2);
const sun = new DirectionalLight('sun', new Vector3(-0.5, -1, -0.3), scene);
sun.intensity = 1.6;
const ground = CreateGround('ground', { width: 4000, height: 4000 }, scene);
const gm = new StandardMaterial('g', scene);
gm.diffuseColor = new Color3(0.33, 0.45, 0.22);
gm.specularColor = Color3.Black();
ground.material = gm;

const state: { ready: boolean | string; shot?: (jx: number, jy: number) => void } = { ready: false };
(window as unknown as { __imp: typeof state }).__imp = state;

(async () => {
  const cat = await AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/');
  const desc = await cat.descriptor(id);
  const imp = createImpostor(scene, cat, desc)!;
  imp.setFadeBand(-1, 0);
  let k = 0;
  for (let i = -3; i <= 3; i++) {
    for (let j = -3; j <= 3; j++) {
      const m = k === 0 ? imp.mesh : imp.mesh.createInstance(`imp_${k}`);
      m.position.set(i * 7 + ((k * 37) % 5) - 2, 0, j * 7 + ((k * 53) % 5) - 2);
      m.rotation.y = ((k * 73) % 360) * Math.PI / 180;
      k++;
    }
  }
  const pxWorld = (2 * dist * Math.tan(FOV / 2)) / engine.getRenderHeight();
  state.shot = (jx: number, jy: number) => {
    camera.target.copyFrom(target.add(new Vector3(jx * pxWorld, jy * pxWorld, 0)));
    scene.render();
  };
  document.getElementById('label')!.textContent = `${id} · ${dist} m · elev ${elev}° · FOV ${FOV}`;
  engine.runRenderLoop(() => scene.render());
  state.ready = true;
})().catch((e: unknown) => { state.ready = String(e); document.getElementById('label')!.textContent = String(e); });
