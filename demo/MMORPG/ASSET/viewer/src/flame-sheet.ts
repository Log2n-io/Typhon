/**
 * Flame close-up sheet (revision 56): every lit prop (`light` descriptor) in its own panel, dim ambient, the prop's
 * light as a point light at `light.pos`, `_FLAGS` R shaded emissive (FlagsMaterialPlugin). `?ids=a,b,…` (required), `?cols=4`,
 * `?ambient=0.25`, `?alpha=` / `?beta=` degrees. A small marker
 * shows `light.pos` with `?marker=1`. `window.__flames.ready`.
 */
import { Engine } from '@babylonjs/core/Engines/engine';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { Light } from '@babylonjs/core/Lights/light';
import { PointLight } from '@babylonjs/core/Lights/pointLight';
import { StandardMaterial } from '@babylonjs/core/Materials/standardMaterial';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { Viewport } from '@babylonjs/core/Maths/math.viewport';
import { CreateGround } from '@babylonjs/core/Meshes/Builders/groundBuilder';
import { CreateSphere } from '@babylonjs/core/Meshes/Builders/sphereBuilder';
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { applyFlagsShading, loadAssetContainer } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const cols = Number(params.get('cols') ?? 4);
const ambient = Number(params.get('ambient') ?? 0.25);
const alpha = (Number(params.get('alpha') ?? 60) * Math.PI) / 180;
const beta = (Number(params.get('beta') ?? 72) * Math.PI) / 180;
const marker = params.get('marker') === '1';

registerBuiltInLoaders();
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.05, 0.05, 0.07, 1);
const hemi = new HemisphericLight('amb', new Vector3(0, 1, 0), scene);
hemi.intensity = ambient;
hemi.groundColor = new Color3(0.1, 0.1, 0.12);
const state: { ready: boolean | string; ids?: string[] } = { ready: false };
(window as unknown as { __flames: typeof state }).__flames = state;
const label = document.getElementById('labels') as HTMLDivElement;

(async () => {
  const cat = await AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/');
  const ids = (params.get('ids') ?? '').split(',').filter((s) => s);
  if (!ids.length) throw new Error('?ids=a,b,… required');
  state.ids = ids;
  const rows = Math.ceil(ids.length / cols);
  scene.activeCameras = [];
  const floorMat = new StandardMaterial('floor', scene);
  floorMat.diffuseColor = new Color3(0.22, 0.2, 0.19);
  for (const [i, id] of ids.entries()) {
    const d = await cat.descriptor(id);
    const lt = d.light!;
    const container = await loadAssetContainer(scene, cat, id);
    const inst = container.instantiateModelsToScene((n) => `${n}_${i}`, false);
    const off = new Vector3(i * 30, 0, 0);
    for (const n of inst.rootNodes) (n as unknown as { position: Vector3 }).position.addInPlace(off);
    const meshes = inst.rootNodes.flatMap((n) => n.getChildMeshes(false));
    applyFlagsShading(meshes);
    const floor = CreateGround(`floor_${i}`, { width: 6, height: 6 }, scene);
    floor.position = off.clone();
    floor.material = floorMat;
    const p = new PointLight(`l_${i}`, new Vector3(...lt.pos).addInPlace(off), scene);
    p.diffuse = new Color3(...lt.color);
    p.range = lt.radius_m;
    p.intensity = 1.5;
    p.falloffType = Light.FALLOFF_STANDARD; // linear to range: inverse-square inside the flame blows it out to white
    p.includedOnlyMeshes = [...meshes, floor];
    if (marker) {
      const s = CreateSphere(`m_${i}`, { diameter: 0.03 }, scene);
      s.position = p.position.clone();
      const sm = new StandardMaterial(`ms_${i}`, scene);
      sm.emissiveColor = new Color3(0, 1, 1);
      sm.disableLighting = true;
      s.material = sm;
    }
    const b = d.bounds.render!;
    const size = Math.max(b[1][0] - b[0][0], b[1][1] - b[0][1], b[1][2] - b[0][2]);
    const target = new Vector3((b[0][0] + b[1][0]) / 2, (lt.pos[1] + (b[0][1] + b[1][1]) / 2) / 2, (b[0][2] + b[1][2]) / 2).addInPlace(off);
    const cam = new ArcRotateCamera(`c_${i}`, alpha, beta, size * 1.5 + 0.3, target, scene);
    cam.minZ = 0.02;
    cam.fov = 0.6;
    const c = i % cols, r = Math.floor(i / cols);
    cam.viewport = new Viewport(c / cols, 1 - (r + 1) / rows, 1 / cols, 1 / rows);
    scene.activeCameras.push(cam);
    const tag = document.createElement('div');
    tag.className = 'tag';
    tag.style.left = `${(100 * c) / cols}%`;
    tag.style.top = `${(100 * r) / rows}%`;
    tag.textContent = `${id}  pos ${lt.pos.map((v) => v.toFixed(2)).join(',')}`;
    label.appendChild(tag);
  }
  engine.runRenderLoop(() => scene.render());
  scene.executeWhenReady(() => setTimeout(() => (state.ready = true), 300));
})().catch((e) => {
  state.ready = String(e);
  label.textContent = String(e);
});
