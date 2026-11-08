/**
 * Viewer for `cu.chars.robot_general` (mmo-asset, catalogue 81; Loïc's request): the robot (Mixamo skeleton, rig:robot) next to a
 * KayKit knight for scale, both cycling the robot animset's clips (the knight plays the KayKit clip of the same name). Clips bind
 * by joint name: each animset group is cloned onto the character's nodes. `?clip=Walking_A` holds one clip; `?cycle=4` seconds.
 */
import { Vector3, type AnimationGroup, type AssetContainer, type Node } from '@babylonjs/core';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';
import { createLabScene } from './babylon/scene';

registerBuiltInLoaders();
const q = new URLSearchParams(location.search);
const CYCLE = Number(q.get('cycle') ?? 4) || 4;
const lab = createLabScene(document.getElementById('view') as HTMLCanvasElement);
const hud = document.getElementById('hud') as HTMLElement;
const status = { ready: false, error: '', clips: [] as string[], clip: '' };
(window as unknown as { __robot: unknown }).__robot = status;

/** Instantiates a character and binds every group of `anims` to it by node name. */
function instance(c: AssetContainer, sets: readonly AssetContainer[], x: number): Map<string, AnimationGroup> {
  const inst = c.instantiateModelsToScene((n) => n, false, { doNotInstantiate: true });
  const root = inst.rootNodes[0] as Node & { position?: Vector3 };
  root.position?.set(x, 0, 0);
  const byName = new Map<string, Node>();
  for (const r of inst.rootNodes) {
    for (const n of [r, ...r.getDescendants(false)]) {
      byName.set(n.name, n);
    }
  }
  inst.animationGroups.forEach((g) => g.dispose());
  const out = new Map<string, AnimationGroup>();
  for (const anims of sets) {
    for (const g of anims.animationGroups) {
      if (out.has(g.name)) {
        continue; // first animset wins (as the lab)
      }
      const k = g.clone(`${g.name}@${String(x)}`, (t: Node) => byName.get(t.name) ?? null);
      k.stop();
      out.set(g.name, k);
    }
  }
  return out;
}

async function main(): Promise<void> {
  const cat = await AssetCatalogue.load(new URL('/assets/', location.href).href);
  const robotSet = cat.query({ kind: 'animset', tags: ['rig:robot'] })[0]?.[0];
  if (!robotSet) {
    throw new Error('no animset tagged rig:robot');
  }
  const kaykitSet = cat.query({ kind: 'animset', tags: ['rig:medium'] }).map(([id]) => id);
  const [robot, robotAnims, knight] = await Promise.all([
    loadAssetContainer(lab.scene, cat, 'cu.chars.robot_general'),
    loadAssetContainer(lab.scene, cat, robotSet),
    loadAssetContainer(lab.scene, cat, 'kk.adv.knight'),
  ]);
  const kkAnims = await Promise.all(kaykitSet.map((id) => loadAssetContainer(lab.scene, cat, id)));
  const r = instance(robot, [robotAnims], -0.9);
  const k = instance(knight, kkAnims, 0.9);
  status.clips = [...r.keys()];
  lab.camera.target = new Vector3(0, 1, 0);
  lab.camera.radius = 5.5;
  lab.camera.alpha = Math.PI / 2;
  let i = 0;
  const play = (name: string): void => {
    for (const g of [...r.values(), ...k.values()]) {
      g.stop();
    }
    r.get(name)?.start(true);
    k.get(name)?.start(true);
    status.clip = name;
    hud.innerHTML = `<b>cu.chars.robot_general</b> (left) · kk.adv.knight (right) · clip <b>${name}</b>${k.has(name) ? '' : ' (no KayKit clip)'}<br>` +
      status.clips.map((c) => `<button data-c="${c}">${c}</button>`).join('') + ` <button data-c="__cycle">cycle</button>`;
  };
  let cycling = !q.get('clip');
  hud.addEventListener('click', (e) => {
    const c = (e.target as HTMLElement).dataset['c'];
    if (c === '__cycle') {
      cycling = true;
    } else if (c) {
      cycling = false;
      play(c);
    }
  });
  play(q.get('clip') ?? status.clips[0] ?? '');
  setInterval(() => {
    if (cycling && status.clips.length) {
      i = (i + 1) % status.clips.length;
      play(status.clips[i] as string);
    }
  }, CYCLE * 1000);
  status.ready = true;
}

lab.engine.runRenderLoop(() => lab.scene.render());
main().catch((e: unknown) => {
  status.error = String(e);
  hud.textContent = `error: ${String(e)}`;
  console.error(e);
});
