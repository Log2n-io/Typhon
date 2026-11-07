/**
 * Forest perf page (05-impostors.md, D17 scaling series): N curated trees of 24 varied assets (shapes × colours) in a
 * 60° sector from 20 m to 1 km in front of a camera 20 m up, thin-instanced per (asset, level). Levels are chosen once
 * per instance by distance (static camera). `?mode=mesh` = mesh LODs only; `?mode=imp` = mesh LODs then the impostor.
 * Contract for tools/perf-trace: `window.__forest.ready`, `setCount(n)`, `probe()` → {cpu, gpu, drawCalls, triangles,
 * meshInstances, impostorInstances}.
 */
import { UniversalCamera } from '@babylonjs/core/Cameras/universalCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
// GPU time from the shared D17 timer: Babylon's captureGPUFrameTime spans the vsync wait (tools/perf-trace README).
import { GpuTimer } from '../../../tools/perf-trace/browser/gpu-timer';
import { StateProbe } from '../../../tools/perf-trace/browser/state-probe';
import { SceneInstrumentation } from '@babylonjs/core/Instrumentation/sceneInstrumentation';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Frustum } from '@babylonjs/core/Maths/math.frustum';
import { Matrix, Quaternion, Vector3 } from '@babylonjs/core/Maths/math.vector';
import type { Mesh } from '@babylonjs/core/Meshes/mesh';
import '@babylonjs/core/Meshes/thinInstanceMesh';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue, type Descriptor } from '@mmorpg/asset';
import { createImpostor, lodIndex, lodLevels, loadAssetContainer, pixelsPerMetreAtOneMetre } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const mode = params.get('mode') ?? 'imp';
const ASSETS = 24;

registerBuiltInLoaders();
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { useLargeWorldRendering: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.55, 0.7, 0.85, 1);
scene.skipPointerMovePicking = true;
const camera = new UniversalCamera('cam', new Vector3(0, 20, 0), scene);
camera.setTarget(new Vector3(0, 10, -100));
camera.maxZ = 2000;
const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.7;
hemi.groundColor = new Color3(0.25, 0.22, 0.2);
new DirectionalLight('sun', new Vector3(-0.5, -1, -0.3), scene).intensity = 1.6;
// perf-trace 0.4.0 contract: the GPU timer runs only when the URL has perfGpu=1 (the vsync-off --gpu-pass); in the
// gating pass it would inflate page CPU and its vsync-on readings are unusable on ANGLE/D3D11 (D17).
const gpuTimer = new GpuTimer((engine as unknown as { _gl: WebGL2RenderingContext })._gl);
if (params.get('perfGpu') === '1') {
  scene.onBeforeRenderObservable.add(() => gpuTimer.begin());
  scene.onAfterRenderObservable.add(() => gpuTimer.end());
}
// perf-trace 0.5.0: GL state counts (draws, program switches, binds) only when perfState=1 (--state-pass): the probe
// wraps every GL call and costs CPU.
const stateProbe = params.get('perfState') === '1'
  ? new StateProbe((engine as unknown as { _gl: WebGL2RenderingContext })._gl)
  : null;
if (stateProbe) {
  scene.onBeforeRenderObservable.add(() => stateProbe.beginFrame());
  scene.onAfterRenderObservable.add(() => stateProbe.endFrame());
}
const sceneInstr = new SceneInstrumentation(scene); // drawCallsCounter: per frame

interface TreeKind {
  levels: { meshes: Mesh[]; switchM: number }[];
  impostor: { mesh: Mesh; switchM: number } | null;
}
const kinds: TreeKind[] = [];
let meshInstances = 0;
let impostorInstances = 0;
// Loic's perf rule: N counts only if the objects are in view. Instances are always submitted (alwaysSelectAsActiveMesh),
// so `visibleInstances` (bounding sphere inside the camera frustum, static camera) is reported beside the spawned N.
let visibleInstances = 0;
let vertices = 0; // D23: submitted vertices per frame (sum over instances of their level's vertex count)

function rng(seed: number) {
  let s = seed >>> 0;
  return () => ((s = (s * 1664525 + 1013904223) >>> 0) / 4294967296);
}

/** Bakes a level mesh to world space (it hangs under gltfpack's quantization nodes) so thin-instance matrices are world. */
function asRoot(m: Mesh) {
  m.computeWorldMatrix(true);
  m.setParent(null);
  m.bakeCurrentTransformIntoVertices();
  m.isVisible = true;
  m.alwaysSelectAsActiveMesh = true; // instances span the whole sector; per-instance culling is out of scope here
  return m;
}

async function load() {
  const catalogue = await AssetCatalogue.load('http://127.0.0.1:5300/');
  const trees = catalogue.query({ kind: 'prop', tags: ['class:tree', 'use:scatter'] }).filter(([, a]) => !a.tags.includes('shape:bare'));
  const pick = Array.from({ length: ASSETS }, (_, k) => trees[Math.floor((k * trees.length) / ASSETS)]![0]);
  const factor = pixelsPerMetreAtOneMetre(camera.fov, engine.getRenderHeight());
  for (const id of pick) {
    const desc: Descriptor = await catalogue.descriptor(id);
    const container = await loadAssetContainer(scene, catalogue, id);
    container.addAllToScene();
    const levels = lodLevels(container, desc, factor).map((l) => ({ meshes: l.meshes.map(asRoot), switchM: l.switchM }));
    const imp = mode === 'imp' ? createImpostor(scene, catalogue, desc, factor) : null;
    if (imp) {
      imp.setFadeBand(imp.switchM, imp.switchM * 1.15);
      imp.mesh.alwaysSelectAsActiveMesh = true;
    }
    kinds.push({ levels, impostor: imp ? { mesh: imp.mesh, switchM: imp.switchM } : null });
  }
}

async function setCount(n: number) {
  const r = rng(n * 7919);
  const buckets = new Map<Mesh, number[]>();
  meshInstances = 0;
  impostorInstances = 0;
  visibleInstances = 0;
  vertices = 0;
  const planes = Frustum.GetPlanes(camera.getViewMatrix(true).multiply(camera.getProjectionMatrix(true)));
  const m = new Matrix();
  for (let i = 0; i < n; i++) {
    const kind = kinds[i % kinds.length]!;
    const d = Math.sqrt(20 * 20 + r() * (1000 * 1000 - 20 * 20)); // uniform by area
    const a = (r() - 0.5) * (Math.PI / 3);
    const pos = new Vector3(Math.sin(a) * d, 0, -Math.cos(a) * d);
    const dist = Vector3.Distance(pos, camera.position);
    Matrix.ComposeToRef(new Vector3(1, 1, 1).scaleInPlace(0.85 + r() * 0.35),
      Quaternion.RotationAxis(Vector3.Up(), r() * Math.PI * 2), pos, m);
    const bs = kind.levels[0]!.meshes[0]!.getBoundingInfo().boundingSphere;
    const centre = pos.add(bs.center.scale(1.2));
    if (planes.every((pl) => pl.dotCoordinate(centre) >= -bs.radius * 1.2)) visibleInstances++;
    const targets = kind.impostor && dist >= kind.impostor.switchM
      ? [kind.impostor.mesh]
      : kind.levels[lodIndex(kind.levels, dist)]!.meshes;
    if (targets[0] === kind.impostor?.mesh) impostorInstances++;
    else meshInstances++;
    for (const t of targets) {
      vertices += t.getTotalVertices();
      let arr = buckets.get(t);
      if (!arr) buckets.set(t, (arr = []));
      for (let k = 0; k < 16; k++) arr.push(m.m[k]!);
    }
  }
  for (const kind of kinds) {
    for (const t of [...kind.levels.flatMap((l) => l.meshes), ...(kind.impostor ? [kind.impostor.mesh] : [])]) {
      const arr = buckets.get(t);
      if (arr) {
        t.thinInstanceSetBuffer('matrix', new Float32Array(arr), 16, true);
        t.setEnabled(true);
      } else {
        t.thinInstanceCount = 0;
        t.setEnabled(false);
      }
    }
  }
  document.getElementById('label')!.textContent = `mode ${mode} · ${n} trees · mesh ${meshInstances} · impostor ${impostorInstances}`;
}

let lastCpu = 0;
engine.runRenderLoop(() => {
  const t = performance.now();
  scene.render();
  lastCpu = performance.now() - t;
});
window.addEventListener('resize', () => engine.resize());

const forest = {
  ready: false,
  setCount,
  probe: () => ({
    cpu: lastCpu,
    gpu: gpuTimer.last,
    drawCalls: sceneInstr.drawCallsCounter.current,
    triangles: Math.round(scene.getActiveIndices() / 3),
    meshInstances,
    impostorInstances,
    visibleInstances,
    vertices,
    fovVDeg: (camera.fov * 180) / Math.PI,
    fovHDeg: (2 * Math.atan(Math.tan(camera.fov / 2) * engine.getAspectRatio(camera)) * 180) / Math.PI,
    sectorDeg: 60,
    ...(stateProbe ? stateProbe.last : {}),
  }),
};
(window as unknown as { __forest: typeof forest }).__forest = forest;
load()
  .then(() => setCount(Number(params.get('n') ?? 1000)))
  .then(() => { forest.ready = true; })
  .catch((e: unknown) => { document.getElementById('label')!.textContent = String(e); });
