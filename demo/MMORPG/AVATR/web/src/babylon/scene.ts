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

export function createLabScene(canvas: HTMLCanvasElement): LabScene {
  const engine = new Engine(canvas, true, {
    useLargeWorldRendering: true,
    preserveDrawingBuffer: true, // screenshots for the report
    stencil: false,
    disableWebGL2Support: false,
  });
  if (engine.webGLVersion < 2) {
    throw new Error('AVATR needs WebGL2');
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
  const shadows = new ShadowGenerator(2048, sun);
  shadows.usePercentageCloserFiltering = true;
  shadows.bias = 0.0005;

  // CreateGround is built on XZ facing +Y in either handedness (a rotated disc was back-face culled in the RH scene).
  const ground = MeshBuilder.CreateGround('ground', { width: 60, height: 60, subdivisions: 1 }, scene);
  const gm = new StandardMaterial('ground', scene);
  gm.diffuseColor = new Color3(0.42, 0.5, 0.36);
  gm.specularColor = Color3.Black();
  ground.material = gm;
  ground.receiveShadows = true;

  window.addEventListener('resize', () => engine.resize());
  return { engine, scene, camera, shadows };
}
