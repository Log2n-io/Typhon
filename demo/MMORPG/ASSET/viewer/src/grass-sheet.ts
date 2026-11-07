/**
 * Near-camera grass check (TERRA 4b): a patch of each tuft model, dense, every yaw, seen from a standing player
 * (`?eye=1.7`, `?pitch=` degrees down, default 12; 45 = look-down) over a ground of `?ground=rrggbb`. `?ids=a,b,…`
 * one row each (1-10 m from the camera); `?tint=rrggbb` multiplies every tuft's albedo (TERRA's per-instance ground
 * tint, for the neutral variants). `window.__grass.ready`.
 */
import { Engine } from '@babylonjs/core/Engines/engine';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { StandardMaterial } from '@babylonjs/core/Materials/standardMaterial';
import { PBRMaterial } from '@babylonjs/core/Materials/PBR/pbrMaterial';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { CreateGround } from '@babylonjs/core/Meshes/Builders/groundBuilder';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { UniversalCamera } from '@babylonjs/core/Cameras/universalCamera';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const ids = (params.get('ids') ?? 'kk.forest.grass_1_a_singlesided.color1').split(',');
const eye = Number(params.get('eye') ?? 1.7);
const pitch = Number(params.get('pitch') ?? 12);
const halfW = Number(params.get("w") ?? 2.5); // patch half-width (m)
const step = Number(params.get("step") ?? 0.4); // tuft spacing (m)
const hex = (s: string | null, d: string) => Color3.FromHexString('#' + (s ?? d));
const ground = hex(params.get('ground'), '6b8a3a');
const gain = Number(params.get('gain') ?? 1.4);
const tint = params.get('tint') ? hex(params.get('tint'), 'ffffff') : null;

registerBuiltInLoaders();
const engine = new Engine(document.getElementById('c') as HTMLCanvasElement, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true;
scene.clearColor = new Color4(0.56, 0.69, 0.82, 1);
const camera = new UniversalCamera('cam', new Vector3(0, eye, 0), scene);
camera.fov = 0.8;
camera.minZ = 0.05;
camera.setTarget(new Vector3(0, eye - Math.tan((pitch * Math.PI) / 180) * 5, -5)); // rows run toward -Z
const hemi = new HemisphericLight('sky', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.7;
hemi.groundColor = new Color3(0.25, 0.22, 0.2);
const sun = new DirectionalLight('sun', new Vector3(-0.5, -1, -0.3), scene);
sun.intensity = 1.1;
const g = CreateGround('ground', { width: 200, height: 200 }, scene);
const gm = new StandardMaterial('g', scene);
gm.disableLighting = true; // the ground shows TERRA's surface colour exactly
gm.emissiveColor = ground;
g.material = gm;
const state: { ready: boolean | string; mats?: string[] } = { ready: false };
(window as unknown as { __grass: typeof state }).__grass = state;

(async () => {
  const cat = await AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/');
  const rowW = 2.2 / Math.max(1, ids.length) * ids.length;
  for (const [r, id] of ids.entries()) {
    const container = await loadAssetContainer(scene, cat, id);
    const x0 = (r - (ids.length - 1) / 2) * 1.6;
    let k = 0;
    for (let d = 1.0; d <= 10; d += step) {
      for (let s = -halfW; s <= halfW; s += step) {
        const inst = container.instantiateModelsToScene((n) => `${n}_${r}_${k}`, false, { doNotInstantiate: true });
        const root = new TransformNode(`t_${r}_${k}`, scene);
        for (const n of inst.rootNodes) n.parent = root;
        root.getChildTransformNodes(false).forEach((n) => { if (/^lod[12]/.test(n.name)) n.setEnabled(false); });
        root.position.set(x0 + s + ((k * 37) % 7) * 0.03, 0, -d - ((k * 53) % 5) * 0.05);
        root.rotation.y = ((k * 47) % 360) * Math.PI / 180;
        if (tint) root.getChildMeshes().forEach((m) => {
          const mat = m.material as PBRMaterial | null;
          if (mat && !mat.name.endsWith(':tinted')) {
            const c = mat.clone(`${mat.name}:tinted`) as PBRMaterial;
            // albedoColor is LINEAR: a gamma-space ground colour must be converted, or the tint washes out;
            // `?gain=` lifts it so neutral (~0.75 grey) × tint lands near the ground's own lightness
            c.albedoColor = tint.toLinearSpace().scale(gain);
            m.material = c;
          }
        });
        k++;
      }
    }
  }
  void rowW;
  document.getElementById('label')!.textContent = `${ids.join('  |  ')}\neye ${eye} m · pitch ${pitch}° · ground #${ground.toHexString().slice(1)}${tint ? ' · tint #' + tint.toHexString().slice(1) : ''}`;
  engine.runRenderLoop(() => scene.render());
  state.mats = [...new Set(scene.meshes.filter((m) => m.isEnabled() && m.material).map((m) => `${m.material!.getClassName()}:${m.material!.name}:${(m.material as PBRMaterial).albedoColor?.toHexString()}`))];
  state.ready = true;
})().catch((e: unknown) => { state.ready = String(e); document.getElementById('label')!.textContent = String(e); });
