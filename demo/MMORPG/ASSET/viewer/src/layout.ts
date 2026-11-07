/**
 * Pieces placed on the DUNGN grid for a context check: `?items=id@x,z,yaw;id@x,z,yaw…` (metres, degrees about +Y),
 * camera `?alpha=&beta=&radius=` around `?target=x,y,z`, eye-height mode `?eye=x,y,z&look=x,y,z`. `window.__layout.ready`.
 */
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { UniversalCamera } from '@babylonjs/core/Cameras/universalCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const vec = (s: string | null, d: string) => Vector3.FromArray((s ?? d).split(',').map(Number));
registerBuiltInLoaders();
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // the asset frame (glTF) IS the scene frame: placements read as on the DUNGN grid
scene.clearColor = new Color4(0.83, 0.85, 0.88, 1);
new HemisphericLight('h', new Vector3(0, 1, 0), scene).intensity = 0.8;
new DirectionalLight('d', new Vector3(-0.4, -1, -0.6), scene).intensity = 1.2;
if (params.get('eye')) {
  const cam = new UniversalCamera('eye', vec(params.get('eye'), '0,1.7,0'), scene);
  cam.fov = 1.0;
  cam.minZ = 0.05;
  cam.setTarget(vec(params.get('look'), '0,1.7,1'));
} else {
  const cam = new ArcRotateCamera('cam', Number(params.get('alpha') ?? '-1.57'), Number(params.get('beta') ?? '0.01'),
    Number(params.get('radius') ?? '22'), vec(params.get('target'), '0,0,0'), scene);
  cam.minZ = 0.1;
}
const state: { ready: boolean | string } = { ready: false };
(window as unknown as { __layout: typeof state }).__layout = state;
(async () => {
  const cat = await AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/');
  for (const [k, item] of (params.get('items') ?? '').split(';').filter(Boolean).entries()) {
    const [id, at] = item.split('@');
    const [x, z, yaw] = (at ?? '0,0,0').split(',').map(Number);
    const c = await loadAssetContainer(scene, cat, id);
    const root = new TransformNode(`i${k}`, scene);
    for (const n of c.instantiateModelsToScene((nm) => `${nm}_${k}`, false, { doNotInstantiate: true }).rootNodes) n.parent = root;
    root.getChildTransformNodes(false).forEach((n) => { if (/^lod[12]/.test(n.name)) n.setEnabled(false); });
    root.position.set(x, 0, z);
    root.rotation.y = ((yaw ?? 0) * Math.PI) / 180;
  }
  engine.runRenderLoop(() => scene.render());
  state.ready = true;
})().catch((e: unknown) => { state.ready = String(e); });
