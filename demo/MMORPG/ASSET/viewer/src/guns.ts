/**
 * Gun review renders (Loïc, firearms decision): `?mode=soldier` = toy soldier holding its rifle in `handslot.r`, idle
 * pose, next to Mannequin_Medium; `?mode=sheet` = every gun / ranged / explosive prop on the 1 m grid, labelled by id.
 * Static views for screenshots; `window.__guns.ready` when placed.
 */
import '@babylonjs/core/Animations/animatable';
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Matrix, Vector3 } from '@babylonjs/core/Maths/math.vector';
import { CreateLineSystem } from '@babylonjs/core/Meshes/Builders/linesBuilder';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { Scene } from '@babylonjs/core/scene';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { bindClipsByName, loadAssetContainer } from '@mmorpg/asset/babylon';

registerBuiltInLoaders();
const params = new URLSearchParams(location.search);
const mode = params.get('mode') ?? 'sheet';
const canvas = document.getElementById('c') as HTMLCanvasElement;
const engine = new Engine(canvas, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // D12: glTF data verbatim
scene.clearColor = new Color4(0.83, 0.85, 0.88, 1);
const hemi = new HemisphericLight('h', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.9;
hemi.groundColor = new Color3(0.4, 0.4, 0.45);
new DirectionalLight('sun', new Vector3(-0.4, -1, -0.6), scene).intensity = 1.2;
const camera = new ArcRotateCamera('cam', 0, 1.2, 5, Vector3.Zero(), scene);
const guns = { ready: false };
(window as unknown as { __guns: typeof guns }).__guns = guns;

function grid(x0: number, x1: number, z0: number, z1: number) {
  const lines: Vector3[][] = [];
  for (let x = Math.floor(x0); x <= x1; x++) lines.push([new Vector3(x, 0, z0), new Vector3(x, 0, z1)]);
  for (let z = Math.floor(z0); z <= z1; z++) lines.push([new Vector3(x0, 0, z), new Vector3(x1, 0, z)]);
  CreateLineSystem('grid', { lines }, scene).color = new Color3(0.45, 0.47, 0.5);
}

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

const SHEET: string[][] = [
  ['kk.adv.shotgun', 'kk.mm4.gun', 'kk.mm4.shotgun', 'kk.mm6.toysoldier_rifle', 'kk.mm6.marksman_rifle',
    'kk.proto.gun_pistol', 'kk.proto.gun_rifle', 'kk.proto.gun_sniper', 'kk.mm4.spaceranger_rifle', 'kk.mm5.combatmech_minigun',
    'kk.adv.crossbow_1handed', 'kk.adv.crossbow_2handed', 'kk.skeletons.skeleton_crossbow', 'kk.mm4.ballistic_shield_a'],
  ['kk.mm4.grenade', 'kk.mm4.clown_bomb', 'kk.adv.smokebomb', 'kk.platformer.bomb_a.red', 'kk.mm4.muzzleflash',
    'kk.mm5.laserbeam', 'kk.adv.turret_base', 'kk.adv.ammo_crate', 'kk.proto.ammo_box', 'kk.proto.ammo_magazine',
    'kk.proto.bullet', 'kk.holiday.snowball_cannon', 'kk.platformer.cannon_base.red'],
];

async function place(cat: AssetCatalogue, id: string) {
  const c = await loadAssetContainer(scene, cat, id);
  const root = new TransformNode(`place:${id}`, scene);
  const inst = c.instantiateModelsToScene((n) => n, false, { doNotInstantiate: true });
  for (const n of inst.rootNodes) n.parent = root;
  return root;
}

async function sheet(cat: AssetCatalogue) {
  // Two rows standing side by side, front view; row 2 is 3 m behind row 1 and the camera is raised so they never
  // overlap. Labels sit above each item, alternating heights so long ids do not collide.
  let maxX = 0;
  for (const [r, row] of SHEET.entries()) {
    let x = 0;
    const z = -r * 3;
    for (const [k, id] of row.entries()) {
      if (!cat.has(id)) continue;
      const b = cat.get(id).bounds!;
      const w = b[1][0] - b[0][0];
      const root = await place(cat, id);
      root.position.set(x - b[0][0], 0, z - (b[0][2] + b[1][2]) / 2);
      label(id.replace(/^kk\./, ''), new Vector3(x + w / 2, b[1][1] + 0.08 + (k % 2) * 0.22, z));
      x += Math.max(w, 0.45) + 0.4;
    }
    maxX = Math.max(maxX, x);
  }
  grid(-0.5, maxX + 0.5, -4.5, 1.5);
  camera.setTarget(new Vector3(maxX / 2, 0.4, -1.3));
  camera.alpha = Math.PI / 2;
  camera.beta = 1.2;
  camera.radius = maxX * 0.62;
}

async function soldier(cat: AssetCatalogue) {
  const man = await place(cat, 'kk.anim.mannequin_medium');
  man.position.x = 1.2;
  const soldierRoot = await place(cat, 'kk.mm6.toysoldier');
  const rifle = await place(cat, 'kk.mm6.toysoldier_rifle');
  const slot = soldierRoot.getDescendants(false).find((n) => n.name === 'handslot.r') as TransformNode;
  rifle.parent = slot;
  rifle.position.setAll(0);
  rifle.rotationQuaternion = null;
  rifle.rotation.setAll(0);
  const set = await loadAssetContainer(scene, cat, 'kk.anim.rig_medium_general');
  const idle = set.animationGroups.find((g) => /^idle/i.test(g.name))?.name;
  for (const r of [soldierRoot, man]) {
    const gs = bindClipsByName(set, r, idle ? [idle] : undefined);
    gs[0]?.start(true);
  }
  label('mm6.toysoldier + toysoldier_rifle (handslot.r)', new Vector3(0, 2.3, 0));
  label('anim.mannequin_medium', new Vector3(1.2, 2.3, 0));
  grid(-3, 2, -2, 2);
  camera.setTarget(new Vector3(0.4, 0.9, 0));
  camera.alpha = Math.PI / 2 + 0.75;
  camera.beta = 1.35;
  camera.radius = 5;
}

AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/')
  .then((cat) => (mode === 'soldier' ? soldier(cat) : sheet(cat)))
  .then(() => { guns.ready = true; })
  .catch((e: unknown) => { document.getElementById('label')!.textContent = e instanceof Error ? String(e.stack) : String(e); });
engine.runRenderLoop(() => scene.render());
addEventListener('resize', () => engine.resize());
