/**
 * Impostor trial (05-impostors.md): mesh (LOD0) and impostor side by side, the same instance yaw per column, to check
 * view selection, orientation, relighting and silhouette. Row z = 0: meshes; row z = −8: impostors.
 * `?id=<tree id>` (default kk.forest.tree_1_a.color1), `?elev=<camera elevation deg>`, `?dist=<camera distance m>`.
 */
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { createImpostor, loadAssetContainer } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const id = params.get('id') ?? 'kk.forest.tree_1_a.color1';
const elev = Number(params.get('elev') ?? 10);
const dist = Number(params.get('dist') ?? 40);
const yaws = [0, 45, 90, 135, 180, 225, 270, 315];

registerBuiltInLoaders();
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { useLargeWorldRendering: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.16, 0.18, 0.22, 1);
const camera = new ArcRotateCamera('cam', Math.PI / 2, Math.PI / 2 - (elev * Math.PI) / 180, dist, new Vector3(24.5, 2, -4), scene);
camera.attachControl(true);
const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.7;
hemi.groundColor = new Color3(0.25, 0.22, 0.2);
const sun = new DirectionalLight('sun', new Vector3(-0.5, -1, -0.3), scene);
sun.intensity = 1.6;

(async () => {
  const catalogue = await AssetCatalogue.load('http://127.0.0.1:5300/');
  const desc = await catalogue.descriptor(id);
  const container = await loadAssetContainer(scene, catalogue, id);
  const imp = createImpostor(scene, catalogue, desc)!;
  imp.setFadeBand(-1, 0); // always fully visible in this trial
  for (const [k, yaw] of yaws.entries()) {
    const inst = container.instantiateModelsToScene((n) => `${n}_${k}`, false, { doNotInstantiate: true });
    const root = new TransformNode(`mesh_${k}`, scene);
    for (const n of inst.rootNodes) n.parent = root;
    root.getChildTransformNodes(false).forEach((n) => { if (/^lod[12]/.test(n.name)) n.setEnabled(false); });
    root.position.set(k * 7, 0, 0);
    root.rotation.y = (yaw * Math.PI) / 180;
    const i = k === 0 ? imp.mesh : imp.mesh.createInstance(`imp_${k}`);
    i.position.set(k * 7, 0, -8);
    i.rotation.y = (yaw * Math.PI) / 180;
  }
  document.getElementById('label')!.textContent = `${id} · elev ${elev}° · dist ${dist} m · columns: instance yaw ${yaws.join(' ')}`;
  (window as unknown as { __compare: unknown }).__compare = (d: number, level: number, yawDeg: number) =>
    compare(container, imp, desc, d, level, yawDeg);
  (window as unknown as { __scene: unknown }).__scene = { scene, camera, imp, container, desc };
  (window as unknown as { __ready: boolean }).__ready = true;
})().catch((e: unknown) => {
  document.getElementById('label')!.textContent = String(e);
  (window as unknown as { __ready: string }).__ready = String(e);
});
/**
 * Pop measurement (requirement 3): ONE tree at the origin, seen from `d` metres at the trial's elevation, drawn once as
 * mesh level `level` and once as the impostor, from the same camera. Returns, over the pixels either covers: the
 * silhouette IoU, the mean RGB of each (0-255, its own covered pixels), and the pixel heights.
 */
async function compare(container: import('@babylonjs/core/assetContainer').AssetContainer,
  imp: import('@mmorpg/asset/babylon').Impostor, desc: import('@mmorpg/asset').Descriptor, d: number, level: number,
  yawDeg: number) {
  engine.stopRenderLoop();
  for (const m of scene.meshes) m.setEnabled(false);
  const inst = container.instantiateModelsToScene((n) => `cmp_${n}`, false, { doNotInstantiate: true });
  const root = new TransformNode('cmp', scene);
  for (const n of inst.rootNodes) n.parent = root;
  root.rotation.y = (yawDeg * Math.PI) / 180;
  const lodName = desc.render.lods[level]!.node!;
  root.getChildTransformNodes(false).forEach((n) => { if (/^lod\d$/.test(n.name)) n.setEnabled(n.name === lodName); });
  root.getChildMeshes().forEach((m) => { m.setEnabled(true); m.isVisible = true; });
  // The impostor's own mesh, moved to the origin for the shot (an instance needs its source enabled and in place).
  const quad = imp.mesh;
  const savedPos = quad.position.clone();
  const savedRot = quad.rotation.y;
  quad.position.set(0, 0, 0);
  quad.rotation.y = (yawDeg * Math.PI) / 180;
  quad.setEnabled(false);
  const target = new Vector3(0, desc.impostor!.center[1], 0);
  camera.setTarget(target);
  camera.radius = d;
  camera.alpha = Math.PI / 2;
  const grab = async () => {
    scene.render();
    const w = engine.getRenderWidth();
    const h = engine.getRenderHeight();
    const px = (await engine.readPixels(0, 0, w, h)) as Uint8Array;
    return { px, w, h };
  };
  const bg = [Math.round(0.16 * 255), Math.round(0.18 * 255), Math.round(0.22 * 255)];
  const covered = (p: Uint8Array, i: number) =>
    Math.abs(p[i]! - bg[0]!) + Math.abs(p[i + 1]! - bg[1]!) + Math.abs(p[i + 2]! - bg[2]!) > 12;
  const meshShot = await grab();
  root.setEnabled(false);
  quad.setEnabled(true);
  const impShot = await grab();
  let both = 0, either = 0;
  const sum = [[0, 0, 0, 0], [0, 0, 0, 0]];
  const rows = [[1e9, -1], [1e9, -1]];
  const cen = [[0, 0], [0, 0]];
  for (let i = 0, k = 0; i < meshShot.px.length; i += 4, k++) {
    const a = covered(meshShot.px, i), b = covered(impShot.px, i);
    if (a || b) either++;
    if (a && b) both++;
    const y = Math.floor(k / meshShot.w);
    for (const [j, on, p] of [[0, a, meshShot.px], [1, b, impShot.px]] as const) {
      if (!on) continue;
      for (let c = 0; c < 3; c++) sum[j]![c]! += p[i + c]!;
      cen[j]![0]! += k % meshShot.w;
      cen[j]![1]! += y;
      sum[j]![3]! += 1;
      rows[j]![0] = Math.min(rows[j]![0]!, y);
      rows[j]![1] = Math.max(rows[j]![1]!, y);
    }
  }
  root.dispose();
  quad.position.copyFrom(savedPos);
  quad.rotation.y = savedRot;
  for (const m of scene.meshes) m.setEnabled(true);
  engine.runRenderLoop(() => scene.render());
  const mean = (j: number) => sum[j]!.slice(0, 3).map((v) => Math.round(v / Math.max(sum[j]![3]!, 1)));
  return {
    d, level, yawDeg, iou: Math.round((both / Math.max(either, 1)) * 1000) / 1000,
    meshRgb: mean(0), impRgb: mean(1), meshPx: sum[0]![3], impPx: sum[1]![3],
    meshHeightPx: rows[0]![1]! - rows[0]![0]! + 1, impHeightPx: rows[1]![1]! - rows[1]![0]! + 1,
    meshCentroid: cen[0]!.map((v) => Math.round(v / Math.max(sum[0]![3]!, 1))),
    impCentroid: cen[1]!.map((v) => Math.round(v / Math.max(sum[1]![3]!, 1))),
    meshRows: rows[0], impRows: rows[1],
  };
}

engine.runRenderLoop(() => scene.render());
window.addEventListener('resize', () => engine.resize());
