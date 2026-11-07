/**
 * Character LOD review (revision 11): each curated character as lod0 | lod1 | lod2, side by side, playing its rig's idle
 * clip (skinning of the merged levels checked in motion). `?flags=1` draws the merged levels' `_FLAGS` as vertex colours
 * (R emissive, G metallic, B layer, A opacity → white for opaque). `?ids=a,b` picks the characters.
 * `window.__chars` = {ready, rows: [{id, level, meshes, primitives, flags: {count, distinct}}]} for scripted checks.
 */
import '@babylonjs/core/Animations/animatable';
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { StandardMaterial } from '@babylonjs/core/Materials/standardMaterial';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Matrix, Vector3 } from '@babylonjs/core/Maths/math.vector';
import type { Mesh } from '@babylonjs/core/Meshes/mesh';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { FLAGS_KIND, applyFlagsShading, bindClipsByName, loadAssetContainer, lodLevels } from '@mmorpg/asset/babylon';
import { ReflectionProbe } from '@babylonjs/core/Probes/reflectionProbe';
import { CreateSphere } from '@babylonjs/core/Meshes/Builders/sphereBuilder';
import { DynamicTexture } from '@babylonjs/core/Materials/Textures/dynamicTexture';

registerBuiltInLoaders();
const params = new URLSearchParams(location.search);
const ids = (params.get('ids') ?? 'kk.adv.knight,kk.mm4.paladin,kk.mm5.witch,kk.skeletons.skeleton_mage,kk.mm5.frostgolem').split(',');
const showFlags = params.get('flags') === '1';
/** `?shade=1`: the merged levels shaded by `_FLAGS` (reader plugin: metallic, emissive, dithered opacity) under a
 * local sky environment, so lod0 (authored PBR) and lod1/lod2 compare like with like. */
const shade = params.get('shade') === '1';
/** `?solo=lod1`: that level only, at the origin, orthographic front view of fixed size: for pixel diffs between levels. */
const solo = params.get('solo');
/** `?face=1`: lod0 | lod1 | lod2 head close-up of ONE character, orthographic front view (face contact sheets). */
const face = params.get('face') === '1';
const canvas = document.getElementById('c') as HTMLCanvasElement;
const engine = new Engine(canvas, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // D12
scene.clearColor = new Color4(0.83, 0.85, 0.88, 1);
const hemi = new HemisphericLight('h', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.9;
hemi.groundColor = new Color3(0.4, 0.4, 0.45);
new DirectionalLight('sun', new Vector3(-0.4, -1, -0.6), scene).intensity = 1.2;
const camera = new ArcRotateCamera('cam', Math.PI / 2, 1.4, 10, Vector3.Zero(), scene);
type Row = { id: string; level: string; meshes: number; primitives: number; flags: { count: number; distinct: string[] } };
const state = { ready: false, rows: [] as Row[] };
(window as unknown as { __chars: typeof state; __scene: Scene }).__chars = state;
(window as unknown as { __scene: Scene }).__scene = scene;

const labels: { el: HTMLDivElement; at: Vector3 }[] = [];
function label(text: string, at: Vector3) {
  const el = document.createElement('div');
  el.textContent = text;
  el.style.cssText = 'position:absolute;transform:translate(-50%,0);font:11px ui-monospace,monospace;color:#111;' +
    'background:rgba(255,255,255,.8);padding:0 3px;white-space:nowrap';
  document.getElementById('tags')!.appendChild(el);
  labels.push({ el, at });
}
scene.onAfterRenderObservable.add(() => {
  const vp = camera.viewport.toGlobal(engine.getRenderWidth(), engine.getRenderHeight());
  for (const l of labels) {
    const p = Vector3.Project(l.at, Matrix.Identity(), scene.getTransformMatrix(), vp);
    l.el.style.left = `${p.x / engine.getHardwareScalingLevel()}px`;
    l.el.style.top = `${p.y / engine.getHardwareScalingLevel()}px`;
  }
});

if (shade) {
  // sky dome rendered into a reflection probe: an environment for metallic PBR without any CDN asset
  const sky = new DynamicTexture('sky', { width: 4, height: 256 }, scene, false);
  const ctx = sky.getContext();
  const g = ctx.createLinearGradient(0, 0, 0, 256);
  g.addColorStop(0, '#9ec6f0'); g.addColorStop(0.5, '#e8eef4'); g.addColorStop(1, '#5a5650');
  ctx.fillStyle = g; ctx.fillRect(0, 0, 4, 256); sky.update();
  const dome = CreateSphere('dome', { diameter: 400, sideOrientation: 1 }, scene);
  const dm = new StandardMaterial('dome', scene);
  dm.emissiveTexture = sky; dm.disableLighting = true; dm.backFaceCulling = false;
  dome.material = dm;
  const probe = new ReflectionProbe('env', 64, scene);
  probe.renderList!.push(dome);
  probe.refreshRate = 1;
  scene.environmentTexture = probe.cubeTexture;
  dome.isVisible = false;
  probe.cubeTexture.onBeforeRenderObservable.add(() => { dome.isVisible = true; });
  probe.cubeTexture.onAfterRenderObservable.add(() => { dome.isVisible = false; });
}
const flagsMaterial = new StandardMaterial('flags', scene);
flagsMaterial.disableLighting = true;
flagsMaterial.emissiveColor = Color3.White();

async function run(cat: AssetCatalogue) {
  let x = 0;
  for (const [row, id] of ids.entries()) {
    const entry = cat.get(id);
    const rig = entry.tags.find((t) => t.startsWith('rig:'))?.slice(4) ?? 'medium';
    const set = await loadAssetContainer(scene, cat, `kk.anim.rig_${rig}_general`);
    const idle = set.animationGroups.find((g) => /^idle/i.test(g.name))?.name;
    const container = await loadAssetContainer(scene, cat, id);
    const descriptor = await cat.descriptor(id);
    const b = entry.bounds!;
    const w = Math.max(b[1][0] - b[0][0], 0.8) + 0.3;
    const z = -row * 0; // one line
    for (const level of solo ? [solo] : ['lod0', 'lod1', 'lod2']) {
      const root = new TransformNode(`${id}:${level}`, scene);
      const inst = container.instantiateModelsToScene((n) => n, false, { doNotInstantiate: true });
      for (const n of inst.rootNodes) n.parent = root;
      const levels = lodLevels(root, descriptor);
      for (const l of levels) for (const m of l.meshes) m.isVisible = l.node === level;
      const meshes = levels.find((l) => l.node === level)?.meshes ?? [];
      if (shade) applyFlagsShading(meshes);
      const distinct = new Set<string>();
      let count = 0;
      for (const m of meshes) {
        const f = m.getVerticesData(FLAGS_KIND);
        if (!f) continue;
        count += f.length / 4;
        for (let i = 0; i < f.length; i += 4) distinct.add([0, 1, 2, 3].map((k) => Math.round(f[i + k] * 255)).join(','));
        if (showFlags) {
          (m as Mesh).setVerticesData('color', f, false, 4);
          m.useVertexColors = true;
          m.hasVertexAlpha = false;
          m.material = flagsMaterial;
        }
      }
      state.rows.push({ id, level, meshes: meshes.length, primitives: meshes.reduce((s, m) => s + (m.subMeshes?.length ?? 0), 0),
        flags: { count, distinct: [...distinct].sort() } });
      root.position.set(x - b[0][0], 0, z);
      bindClipsByName(set, root, idle ? [idle] : undefined)[0]?.start(true);
      if (!solo && !face) label(`${id.replace(/^kk\./, '')} ${level}`, new Vector3(x + w / 2, b[1][1] + 0.1 + (level === 'lod1' ? 0.25 : 0), z));
      x += w;
    }
    x += 0.6;
  }
  if (face) {
    const b = cat.get(ids[0]).bounds!;
    const top = b[1][1];
    const half = top * 0.24; // chibi heads: the top ~45 % of the height
    camera.mode = ArcRotateCamera.ORTHOGRAPHIC_CAMERA;
    const aspect = engine.getRenderWidth() / engine.getRenderHeight();
    const halfW = Math.max(x / 2, half * aspect);
    camera.orthoLeft = -halfW; camera.orthoRight = halfW;
    camera.orthoTop = halfW / aspect; camera.orthoBottom = -halfW / aspect;
    camera.setTarget(new Vector3((x - 0.6) / 2, top - half, 0));
    camera.alpha = Math.PI / 2;
    camera.beta = Math.PI / 2;
    camera.radius = 10;
    return;
  }
  if (solo) {
    const b = cat.get(ids[0]).bounds!;
    const h = b[1][1] - b[0][1];
    camera.mode = ArcRotateCamera.ORTHOGRAPHIC_CAMERA;
    const aspect = engine.getRenderWidth() / engine.getRenderHeight();
    camera.orthoTop = h * 0.55; camera.orthoBottom = -h * 0.55;
    camera.orthoLeft = -h * 0.55 * aspect; camera.orthoRight = h * 0.55 * aspect;
    camera.setTarget(new Vector3((b[1][0] - b[0][0]) / 2, h / 2, 0));
    camera.alpha = Math.PI / 2;
    camera.beta = Math.PI / 2;
    camera.radius = 10;
    return;
  }
  camera.setTarget(new Vector3(x / 2, 0.9, 0)); // recomputes alpha/beta: set them after
  camera.alpha = Math.PI / 2;
  camera.beta = 1.4;
  camera.radius = x * 0.62;
}

AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/')
  .then(run)
  .then(() => { state.ready = true; })
  .catch((e: unknown) => { document.getElementById('label')!.textContent = e instanceof Error ? String(e.stack) : String(e); });
engine.runRenderLoop(() => scene.render());
addEventListener('resize', () => engine.resize());
