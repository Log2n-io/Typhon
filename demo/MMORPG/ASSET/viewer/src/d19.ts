/**
 * D19 review renders (Loïc decides the ambiguous characters): `?ids=a,b,…` side by side at one scale, orthographic,
 * on the 1 m grid, idle pose frozen at `?frame=` (default 10), each with its kit at identity grip: first item in
 * `handslot.r`, second in `handslot.l`, further items on the ground beside it. `?view=34|front|back`, `?labels=0`.
 * Kit = props of the character's pack named `<character>_*` (helpers/protagonists: none). `window.__d19.ready`.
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
const ids = (params.get('ids') ?? 'kk.adv.knight').split(',');
const view = params.get('view') ?? '34';
const frame = Number(params.get('frame') ?? '10');
const showLabels = params.get('labels') !== '0';
const canvas = document.getElementById('c') as HTMLCanvasElement;
const engine = new Engine(canvas, true, { preserveDrawingBuffer: true, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // D12
scene.clearColor = new Color4(0.83, 0.85, 0.88, 1);
const hemi = new HemisphericLight('h', new Vector3(0, 1, 0), scene);
hemi.intensity = 0.95;
hemi.groundColor = new Color3(0.45, 0.45, 0.5);
new DirectionalLight('sun', new Vector3(-0.3, -1, -0.8), scene).intensity = 1.1;
const camera = new ArcRotateCamera('cam', Math.PI / 2, 1.35, 30, Vector3.Zero(), scene);
camera.mode = ArcRotateCamera.ORTHOGRAPHIC_CAMERA;
const state = { ready: false, kit: {} as Record<string, string[]> };
(window as unknown as { __d19: typeof state }).__d19 = state;

const labels: { el: HTMLDivElement; at: Vector3 }[] = [];
function label(text: string, at: Vector3) {
  if (!showLabels) return;
  const el = document.createElement('div');
  el.textContent = text;
  el.style.cssText = 'position:absolute;transform:translate(-50%,0);font:15px ui-monospace,monospace;color:#111;' +
    'background:rgba(255,255,255,.85);padding:1px 4px;white-space:nowrap';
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

async function place(cat: AssetCatalogue, id: string) {
  const c = await loadAssetContainer(scene, cat, id);
  const root = new TransformNode(`place:${id}`, scene);
  const inst = c.instantiateModelsToScene((n) => n, false, { doNotInstantiate: true });
  for (const n of inst.rootNodes) n.parent = root;
  return root;
}

const ROLE_COLOUR: Record<string, Color3> = {
  floor: new Color3(0.1, 0.75, 0.2), ramp: new Color3(0.1, 0.6, 0.9), wall: new Color3(0.9, 0.15, 0.15),
  obstacle: new Color3(1, 0.55, 0),
};

/** Collider boxes (cylinders as their bounding box) as wireframes in the asset frame, coloured by role. */
async function drawColliders(cat: AssetCatalogue, id: string, root: TransformNode) {
  const d = (await cat.descriptor(id)) as unknown as {
    colliders?: { role: string; shape: string; center: number[]; size?: number[]; radius?: number; height?: number; from?: number[]; to?: number[]; width?: number }[];
  };
  for (const [i, c] of (d.colliders ?? []).entries()) {
    if (c.shape === 'ramp') { // the walk surface: a quad from `from` to `to`, `width` across (horizontal, perpendicular)
      const f = Vector3.FromArray(c.from!), t = Vector3.FromArray(c.to!);
      const dir = new Vector3(t.x - f.x, 0, t.z - f.z).normalize();
      const side = new Vector3(-dir.z, 0, dir.x).scale(c.width! / 2);
      const q = [f.add(side), t.add(side), t.subtract(side), f.subtract(side)];
      const ls = CreateLineSystem(`col:${id}:${i}`, { lines: [[q[0], q[1], q[2], q[3], q[0]], [q[0], q[2]], [q[1], q[3]]] }, scene);
      ls.color = new Color3(0.1, 0.6, 0.9);
      ls.parent = root;
      continue;
    }
    const o = c as unknown as { half?: number[]; axis_x?: number[] };
    if (c.shape === 'obb' && o.half && o.axis_x) { // revision 55: corners from axis_x (local +z = [-az, ax]), + - x only
      const [ax, az] = o.axis_x;
      const [hx, hy, hz] = o.half;
      const P = (sx: number, sy: number, sz2: number) => new Vector3(c.center[0] + sx * hx * ax - sz2 * hz * az,
        c.center[1] + sy * hy, c.center[2] + sx * hx * az + sz2 * hz * ax);
      const k = [[-1, -1], [1, -1], [1, 1], [-1, 1]];
      const lines: Vector3[][] = [];
      for (let i = 0; i < 4; i++) {
        const [a, b] = [k[i], k[(i + 1) % 4]];
        lines.push([P(a[0], -1, a[1]), P(b[0], -1, b[1])], [P(a[0], 1, a[1]), P(b[0], 1, b[1])], [P(a[0], -1, a[1]), P(a[0], 1, a[1])]);
      }
      const ls = CreateLineSystem(`col:${id}:${i}`, { lines }, scene);
      ls.color = ROLE_COLOUR[c.role] ?? new Color3(1, 1, 1);
      ls.parent = root;
      continue;
    }
    const sz = c.size ?? [2 * c.radius!, c.height!, 2 * c.radius!];
    const lo = c.center.map((v, k) => v - sz[k] / 2);
    const hi = c.center.map((v, k) => v + sz[k] / 2);
    const P = (x: number, y: number, z: number) => new Vector3(x ? hi[0] : lo[0], y ? hi[1] : lo[1], z ? hi[2] : lo[2]);
    const lines: Vector3[][] = [];
    for (const [a, b] of [[0, 1], [2, 3], [4, 5], [6, 7], [0, 2], [1, 3], [4, 6], [5, 7], [0, 4], [1, 5], [2, 6], [3, 7]]) {
      lines.push([P(a & 1, (a >> 1) & 1, (a >> 2) & 1), P(b & 1, (b >> 1) & 1, (b >> 2) & 1)]);
    }
    const ls = CreateLineSystem(`col:${id}:${i}`, { lines }, scene);
    ls.color = ROLE_COLOUR[c.role] ?? new Color3(1, 1, 1);
    ls.parent = root;
  }
}

function kitOf(cat: AssetCatalogue, id: string): string[] {
  const name = id.split('.').pop()!;
  if (/^(helper|protagonist)_/.test(name)) return [];
  // a character's kit only: for props and tiles the prefix pulled in unrelated pieces (floor_tile_large drew
  // floor_tile_large_rocks over itself, 0.8 m aside: read as a collider offset on the pit-edge sheet)
  if (cat.query({ kind: 'character' }).every(([k]) => k !== id)) return [];
  const prefix = `${id}_`;
  const worn = /backpack|bag|quiver/; // carried on the back: shown on the ground, never in a hand
  return cat.query({ kind: 'prop' }).map(([k]) => k).filter((k) => k.startsWith(prefix))
    .sort((a, b) => Number(worn.test(a)) - Number(worn.test(b)) || a.localeCompare(b));
}

async function run(cat: AssetCatalogue) {
  const spacing = Number(params.get('spacing') ?? '1.9');
  let maxH = 0;
  let right = 0; // rightmost ground item, so the frame holds it
  for (const [i, id] of ids.entries()) {
    const x = i * spacing;
    const root = await place(cat, id);
    root.position.x = x;
    root.rotation.y = (Number(params.get('yaw') ?? '0') * Math.PI) / 180; // ?yaw=<deg>: turn every item (side views)
    if (params.get('colliders') === '1') await drawColliders(cat, id, root); // ?colliders=1: the descriptor's boxes
    const openNode = params.get('open_node'); // ?open_node=<name>&open=<deg>&hinge=x,y,z: swing an opening part
    if (openNode) {
      const part = root.getDescendants(false).find((n) => n.name.endsWith(openNode)) as TransformNode | undefined;
      if (part) {
        const [hx, hy, hz] = (params.get('hinge') ?? '0,0,0').split(',').map(Number);
        part.rotationQuaternion = null;
        part.setPivotPoint(new Vector3(hx, hy, hz));
        part.rotation.y = (Number(params.get('open') ?? '90') * Math.PI) / 180;
      }
    }
    const kit = kitOf(cat, id);
    state.kit[id] = kit;
    const slots = ['handslot.r', 'handslot.l'];
    for (const [k, item] of kit.entries()) {
      const r = await place(cat, item);
      const slot = k < 2 && !/backpack|bag|quiver/.test(item) ? (root.getDescendants(false).find((n) => n.name === slots[k]) as TransformNode | undefined) : undefined;
      if (slot) {
        r.parent = slot;
        r.position.setAll(0);
        r.rotationQuaternion = null;
        r.rotation.setAll(0);
      } else {
        r.position.set(x + 0.8 + 0.45 * Math.max(0, k - 2), 0, -0.2); // on the ground, beside it (never in front)
        right = Math.max(right, r.position.x + 0.5);
      }
    }
    const rig = cat.get(id).tags.find((t) => t.startsWith('rig:'))?.slice(4) ?? 'medium';
    const set = await loadAssetContainer(scene, cat, `kk.anim.rig_${rig}_general`);
    const idle = set.animationGroups.find((g) => /^idle/i.test(g.name))?.name;
    const g = bindClipsByName(set, root, idle ? [idle] : undefined)[0];
    if (g) { g.start(false); g.goToFrame(frame); g.pause(); }
    const h = cat.get(id).bounds![1][1];
    maxH = Math.max(maxH, h);
    label(id.replace(/^kk\./, ''), new Vector3(x, h + 0.15, 0));
  }
  const x1 = Math.max((ids.length - 1) * spacing, right - spacing / 2);
  const lines: Vector3[][] = [];
  for (let x = -1; x <= Math.ceil(x1) + 1; x++) lines.push([new Vector3(x, 0, -1), new Vector3(x, 0, 2)]);
  for (let z = -1; z <= 2; z++) lines.push([new Vector3(-1, 0, z), new Vector3(Math.ceil(x1) + 1, 0, z)]);
  CreateLineSystem('grid', { lines }, scene).color = new Color3(0.45, 0.47, 0.5);
  camera.setTarget(new Vector3(x1 / 2, maxH * 0.5, 0)); // recomputes alpha/beta: set after
  camera.alpha = view === 'back' ? -Math.PI / 2 : view === 'front' ? Math.PI / 2 : Math.PI / 2 - 0.55;
  camera.beta = Number(params.get('beta') ?? '1.38'); // ?beta=0.05: from above
  camera.radius = 30;
  const aspect = engine.getRenderWidth() / engine.getRenderHeight();
  const halfW = Math.max((x1 + spacing) / 2 + 0.3, (maxH * 0.62) * aspect);
  camera.orthoLeft = -halfW; camera.orthoRight = halfW;
  camera.orthoTop = halfW / aspect; camera.orthoBottom = -halfW / aspect;
}

AssetCatalogue.load(params.get('assets') ?? 'http://127.0.0.1:5300/')
  .then(run)
  .then(() => { state.ready = true; })
  .catch((e: unknown) => { document.getElementById('label')!.textContent = e instanceof Error ? String(e.stack) : String(e); });
engine.runRenderLoop(() => scene.render());
addEventListener('resize', () => engine.resize());
