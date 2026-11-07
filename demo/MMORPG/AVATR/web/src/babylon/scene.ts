/**
 * Engine + scene shell for every lab scene: WebGL2, `useLargeWorldRendering` (D6), right-handed before anything is
 * created or loaded (D12), an orbit camera, a sun and a ground disc.
 */
import {
  ArcRotateCamera,
  Color3,
  Color4,
  DirectionalLight,
  Engine,
  HemisphericLight,
  MeshBuilder,
  ReflectionProbe,
  Scene,
  ShadowGenerator,
  StandardMaterial,
  Vector3,
} from '@babylonjs/core';

export interface LabScene {
  readonly engine: Engine;
  readonly scene: Scene;
  readonly camera: ArcRotateCamera;
  readonly shadows: ShadowGenerator;
}

/**
 * Backbuffer knobs for the weak-GPU split (perf-trace plan `weak-gpu-split`). `renderScale` multiplies the canvas's CSS
 * size (1 = one backbuffer pixel per CSS pixel, Babylon's default without `adaptToDeviceRatio`; 0.5 = a quarter of the
 * pixels); `antialias` is the context's MSAA, fixed at creation.
 */
export interface LabSceneOptions {
  readonly antialias?: boolean;
  readonly renderScale?: number;
}

export function createLabScene(canvas: HTMLCanvasElement, options: LabSceneOptions = {}): LabScene {
  const engine = new Engine(canvas, options.antialias ?? true, {
    useLargeWorldRendering: true,
    preserveDrawingBuffer: true, // screenshots for the report
    stencil: false,
    // opaque canvas: a shader writing coverage or < 1 into alpha (ASSET impostors, alpha-to-coverage) would otherwise be
    // composited over the page by the browser (light halos and specks readPixels never sees; mmo-terra, 2026-11-07)
    alpha: false,
    disableWebGL2Support: false,
  });
  if (engine.webGLVersion < 2) {
    throw new Error('AVATR needs WebGL2');
  }
  const renderScale = options.renderScale ?? 1;
  if (renderScale > 0 && renderScale !== 1) {
    engine.setHardwareScalingLevel(1 / renderScale);
  }
  const scene = new Scene(engine);
  scene.useRightHandedSystem = true; // D12: before anything is created or loaded
  scene.clearColor = new Color4(0.55, 0.65, 0.75, 1);

  const camera = new ArcRotateCamera('cam', Math.PI / 2, 1.2, 6, new Vector3(0, 1.1, 0), scene);
  camera.lowerRadiusLimit = 0.5;
  camera.upperRadiusLimit = 200;
  camera.wheelDeltaPercentage = 0.02;
  camera.minZ = 0.05;
  camera.attachControl(canvas, true);

  const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
  hemi.intensity = 0.55;
  hemi.groundColor = new Color3(0.35, 0.3, 0.25);
  const sun = new DirectionalLight('sun', new Vector3(-0.4, -1, -0.6).normalize(), scene);
  sun.position = new Vector3(8, 16, 12);
  sun.intensity = 1.6;
  // `?smap=1024` / `?pcf=low|medium|high` (M3 GPU margin experiments): shadow map size and PCF quality
  const q = new URLSearchParams(location.search);
  const smap = Number(q.get('smap') ?? 2048) || 2048;
  const shadows = new ShadowGenerator(smap, sun);
  shadows.usePercentageCloserFiltering = true;
  // PCF quality default LOW (window #5 street candidate: −0.6 ms GPU); `?pcf=medium|high` for comparisons
  const pcf = q.get('pcf') ?? 'low';
  shadows.filteringQuality = pcf === 'low' ? ShadowGenerator.QUALITY_LOW : pcf === 'medium' ? ShadowGenerator.QUALITY_MEDIUM : ShadowGenerator.QUALITY_HIGH;
  shadows.bias = 0.0005;

  // CreateGround is built on XZ facing +Y in either handedness (a rotated disc was back-face culled in the RH scene).
  const ground = MeshBuilder.CreateGround('ground', { width: 60, height: 60, subdivisions: 1 }, scene);
  const gm = new StandardMaterial('ground', scene);
  gm.diffuseColor = new Color3(0.42, 0.5, 0.36);
  gm.specularColor = Color3.Black();
  ground.material = gm;
  ground.receiveShadows = true;

  // Environment for PBR: KayKit's metallic materials (Paladin, Black Knight…) render black without one. No external
  // HDR file (assets only through ASSET): a reflection probe renders the lab's own sky + ground once into a cube map.
  const sky = MeshBuilder.CreateSphere('sky', { diameter: 400, segments: 16, sideOrientation: 1 /* BACKSIDE */ }, scene);
  const skyMat = new StandardMaterial('sky', scene);
  skyMat.emissiveColor = new Color3(0.62, 0.72, 0.85);
  skyMat.disableLighting = true;
  skyMat.backFaceCulling = false;
  sky.material = skyMat;
  sky.isPickable = false;
  sky.infiniteDistance = true;
  const probe = new ReflectionProbe('env', 128, scene);
  probe.position = new Vector3(0, 2, 0);
  probe.renderList?.push(sky, ground);
  probe.refreshRate = 0; // RENDER_ONCE
  scene.environmentTexture = probe.cubeTexture;
  scene.environmentIntensity = 0.6;

  window.addEventListener('resize', () => engine.resize());
  return { engine, scene, camera, shadows };
}
