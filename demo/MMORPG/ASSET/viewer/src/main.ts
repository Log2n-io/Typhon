/**
 * Asset browser (A1): lists, filters and previews every published asset through @mmorpg/asset, from `asset serve`.
 * No KayKit path anywhere: the only input is the asset server URL.
 *
 * URL parameters: `assets` (default http://127.0.0.1:5300/), `id` (asset to open), `scale` (open the scale check of a
 * pack), `with` (scale check: explicit ids instead of the spread), `v` (pin a catalogue version).
 *
 * Views:
 * - single: one asset, framed, with its bounds, the 1 m grid and the origin axes; characters play clips of their rig's
 *   canonical animset, bound by joint name.
 * - scale check: the two KayKit mannequins next to a spread of one pack's assets (smallest to tallest), on the 1 m grid,
 *   so pack scales can be compared with a character (evidence for the per-pack scale decision).
 */
import '@babylonjs/core/Animations/animatable';
import '@babylonjs/core/Helpers/sceneHelpers';
import { ArcRotateCamera } from '@babylonjs/core/Cameras/arcRotateCamera';
import { Engine } from '@babylonjs/core/Engines/engine';
import { HemisphericLight } from '@babylonjs/core/Lights/hemisphericLight';
import { DirectionalLight } from '@babylonjs/core/Lights/directionalLight';
import { Color3, Color4 } from '@babylonjs/core/Maths/math.color';
import { Vector3 } from '@babylonjs/core/Maths/math.vector';
import { CreateLineSystem } from '@babylonjs/core/Meshes/Builders/linesBuilder';
import type { LinesMesh } from '@babylonjs/core/Meshes/linesMesh';
import { TransformNode } from '@babylonjs/core/Meshes/transformNode';
import { Scene } from '@babylonjs/core/scene';
import type { AssetContainer } from '@babylonjs/core/assetContainer';
import type { AnimationGroup } from '@babylonjs/core/Animations/animationGroup';
import { registerBuiltInLoaders } from '@babylonjs/loaders/dynamic';
import { AssetCatalogue, KINDS, networkFetchBytes, type Aabb, type AssetQuery, type CatalogueAsset, type Kind } from '@mmorpg/asset';
import { applyLods, bindClipsByName, loadAssetContainer, pixelsPerMetreAtOneMetre } from '@mmorpg/asset/babylon';

const params = new URLSearchParams(location.search);
const ASSETS = params.get('assets') ?? 'http://127.0.0.1:5300/';
const MANNEQUINS = ['kk.anim.mannequin_medium', 'kk.anim.mannequin_large'];

const $ = <T extends HTMLElement>(id: string) => document.getElementById(id) as T;
const kindSel = $<HTMLSelectElement>('kind');
const packSel = $<HTMLSelectElement>('pack');
const variantSel = $<HTMLSelectElement>('variant');
const groupSel = $<HTMLSelectElement>('group');
const search = $<HTMLInputElement>('search');
const list = $<HTMLUListElement>('list');
const tagBox = $<HTMLDivElement>('tags');
const tagSum = $<HTMLElement>('tagsum');
/** Tags picked in the tag panel: an asset must carry all of them. */
const picked = new Set<string>();
const count = $<HTMLDivElement>('count');
const info = $<HTMLDivElement>('info');
const perf = $<HTMLDivElement>('perf');
const status = $<HTMLDivElement>('status');
const clipSel = $<HTMLSelectElement>('clip');
const playBtn = $<HTMLButtonElement>('play');
const scaleBtn = $<HTMLButtonElement>('scale');
const boundsChk = $<HTMLInputElement>('bounds');

registerBuiltInLoaders();
const canvas = $<HTMLCanvasElement>('c');
const engine = new Engine(canvas, true, { useLargeWorldRendering: true, alpha: false }); // D6
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // D12: before anything is loaded
scene.clearColor = new Color4(0.16, 0.18, 0.22, 1);
const camera = new ArcRotateCamera('cam', Math.PI / 4, Math.PI / 3, 6, Vector3.Zero(), scene);
camera.attachControl(canvas, false); // false: the wheel zooms without scrolling the page
camera.wheelPrecision = 40;
camera.minZ = 0.01;
new HemisphericLight('sky', new Vector3(0, 1, 0), scene).intensity = 0.7;
const sun = new DirectionalLight('sun', new Vector3(-0.5, -1, -0.3), scene);
sun.intensity = 1.6;

// ------------------------------------------------------------ overlays

/** 1 m grid (every 10 m brighter) on y = 0, and the origin axes (X red, Y green, Z blue, 1 m). */
function buildGrid(half: number) {
  const minor: Vector3[][] = [];
  const major: Vector3[][] = [];
  for (let i = -half; i <= half; i++) {
    const target = i % 10 === 0 ? major : minor;
    target.push([new Vector3(i, 0, -half), new Vector3(i, 0, half)], [new Vector3(-half, 0, i), new Vector3(half, 0, i)]);
  }
  const a = CreateLineSystem('grid1m', { lines: minor }, scene);
  a.color = new Color3(0.32, 0.35, 0.4);
  const b = CreateLineSystem('grid10m', { lines: major }, scene);
  b.color = new Color3(0.55, 0.6, 0.66);
  const axes: [Vector3, Color3][] = [
    [new Vector3(1, 0, 0), new Color3(1, 0.3, 0.3)],
    [new Vector3(0, 1, 0), new Color3(0.3, 1, 0.3)],
    [new Vector3(0, 0, 1), new Color3(0.35, 0.55, 1)],
  ];
  for (const [dir, color] of axes) {
    const l = CreateLineSystem('axis', { lines: [[new Vector3(0, 0.002, 0), dir.add(new Vector3(0, 0.002, 0))]] }, scene);
    l.color = color;
  }
}
buildGrid(60);

function boxLines(b: Aabb, at: Vector3, color: Color3): LinesMesh {
  const [lo, hi] = b;
  const c = (x: number, y: number, z: number) => new Vector3(x, y, z).addInPlace(at);
  const p = [
    c(lo[0], lo[1], lo[2]), c(hi[0], lo[1], lo[2]), c(hi[0], lo[1], hi[2]), c(lo[0], lo[1], hi[2]),
    c(lo[0], hi[1], lo[2]), c(hi[0], hi[1], lo[2]), c(hi[0], hi[1], hi[2]), c(lo[0], hi[1], hi[2]),
  ];
  const e = [[0, 1], [1, 2], [2, 3], [3, 0], [4, 5], [5, 6], [6, 7], [7, 4], [0, 4], [1, 5], [2, 6], [3, 7]];
  const mesh = CreateLineSystem('bounds', { lines: e.map(([i, j]) => [p[i]!, p[j]!]) }, scene);
  mesh.color = color;
  return mesh;
}

// ------------------------------------------------------------ state

interface Placed {
  container: AssetContainer;
  root: TransformNode;
  bounds: LinesMesh | null;
}

let catalogue: AssetCatalogue;
let placed: Placed[] = [];
let single: { id: string; groups: AnimationGroup[] } | null = null;
let animset: { id: string; container: AssetContainer } | null = null;
const containers = new Map<string, Promise<AssetContainer>>();

function setStatus(text: string) {
  status.textContent = text;
}

function container(id: string): Promise<AssetContainer> {
  let p = containers.get(id);
  if (!p) {
    p = loadAssetContainer(scene, catalogue, id);
    p.catch(() => containers.delete(id));
    containers.set(id, p);
  }
  return p;
}

function clearPlaced() {
  single?.groups.forEach((g) => g.dispose());
  single = null;
  for (const p of placed) {
    p.bounds?.dispose();
    p.root.dispose(false, false);
  }
  placed = [];
}

/** Instantiates an asset at `at` (its origin there, no rotation, no scale: data verbatim). */
async function place(id: string, at: Vector3): Promise<Placed> {
  const c = await container(id);
  const root = new TransformNode(`place:${id}`, scene);
  root.position.copyFrom(at);
  const inst = c.instantiateModelsToScene((name) => name, false, { doNotInstantiate: true });
  for (const n of inst.rootNodes) n.parent = root;
  const b = catalogue.get(id).bounds;
  const p: Placed = { container: c, root, bounds: b ? boxLines(b, at, new Color3(1, 0.85, 0.2)) : null };
  if (p.bounds) p.bounds.isVisible = boundsChk.checked;
  (p as Placed & { groups?: AnimationGroup[] }).groups = inst.animationGroups;
  placed.push(p);
  return p;
}

function frame(lo: Vector3, hi: Vector3) {
  // Fit the bounding sphere in the narrower of the vertical / horizontal fields of view.
  camera.setTarget(lo.add(hi).scale(0.5));
  const r = Math.max(hi.subtract(lo).length() / 2, 0.05);
  const aspect = engine.getRenderWidth() / Math.max(1, engine.getRenderHeight());
  const half = Math.min(camera.fov / 2, Math.atan(Math.tan(camera.fov / 2) * aspect));
  camera.radius = (r / Math.sin(half)) * 1.05;
  camera.minZ = Math.max(0.01, camera.radius / 1000);
}

function height(b: Aabb | null) {
  return b ? b[1][1] - b[0][1] : 0;
}

function fmt(n: number) {
  return n.toFixed(2);
}

// ------------------------------------------------------------ list and filters

function currentQuery(): AssetQuery {
  const tags: string[] = [];
  if (packSel.value) tags.push(`pack:${packSel.value}`);
  if (variantSel.value) tags.push(`variant:${variantSel.value}`);
  if (groupSel.value) tags.push(`group:${groupSel.value}`);
  const q: { kind?: Kind; tags?: string[] } = { tags };
  if (kindSel.value) q.kind = kindSel.value as Kind;
  return q;
}

function renderList() {
  const needle = search.value.trim().toLowerCase();
  const base = catalogue.query(currentQuery()).filter(([id]) => !needle || id.includes(needle));
  const rows = base.filter(([, a]) => matchesPicked(a));
  renderTags(base);
  count.textContent = `${rows.length} / ${catalogue.size} assets · catalogue ${catalogue.version}`;
  list.replaceChildren(
    ...rows.slice(0, 3000).map(([id, a]) => {
      const li = document.createElement('li');
      li.textContent = `${id}  ·  ${a.triangles} tris · ${fmt(height(a.bounds))} m`;
      li.dataset['id'] = id;
      if (single?.id === id) li.className = 'sel';
      return li;
    }),
  );
}

/** Prefixes the tag panel leaves out: `family:` (≈ one model each, the id filter finds them) and the dropdown ones. */
const HIDDEN_PREFIXES = new Set(['family', 'kind', 'pack', 'variant', 'group']);
const prefixOf = (t: string) => (t.includes(':') ? t.slice(0, t.indexOf(':')) : '(other)');
/** Prefixes the user expanded in the panel (kept across re-renders). */
const openPrefixes = new Set<string>();

/** Faceted match: OR between the picked values of one prefix, AND between prefixes. `skip`: ignore that prefix. */
function matchesPicked(a: CatalogueAsset, skip?: string) {
  const by = new Map<string, string[]>();
  for (const t of picked) {
    const p = prefixOf(t);
    if (p !== skip) by.set(p, [...(by.get(p) ?? []), t]);
  }
  for (const vs of by.values()) if (!vs.some((t) => a.tags.includes(t))) return false;
  return true;
}

/** Tag panel: picked tags on top, then one collapsible group per prefix. A value's count is what the list would hold
 *  with it added (facet counts: the rows are filtered by every other prefix's picks, not its own). */
function renderTags(base: [string, CatalogueAsset][]) {
  const prefixes = new Set<string>();
  for (const [, a] of base) for (const t of a.tags) if (!HIDDEN_PREFIXES.has(prefixOf(t))) prefixes.add(prefixOf(t));
  for (const t of picked) prefixes.add(prefixOf(t));
  const chip = (t: string, label: string, on: boolean) => {
    const b = document.createElement('span');
    b.className = on ? 'tag on' : 'tag';
    b.textContent = label;
    b.dataset['tag'] = t;
    return b;
  };
  const top = document.createElement('div');
  top.className = 'picked';
  top.append(...[...picked].sort().map((t) => chip(t, `${t} ×`, true)));
  const groups = [...prefixes].sort().map((pre) => {
    const counts = new Map<string, number>();
    for (const [, a] of base) {
      if (!matchesPicked(a, pre)) continue;
      for (const t of a.tags) if (prefixOf(t) === pre) counts.set(t, (counts.get(t) ?? 0) + 1);
    }
    const d = document.createElement('details');
    d.open = openPrefixes.has(pre);
    d.addEventListener('toggle', () => (d.open ? openPrefixes.add(pre) : openPrefixes.delete(pre)));
    const sum = document.createElement('summary');
    const n = [...picked].filter((t) => prefixOf(t) === pre).length;
    sum.textContent = `${pre} (${counts.size})${n ? ` · ${n} picked` : ''}`;
    const box = document.createElement('div');
    box.className = 'chips';
    const all = [...counts.keys()].every((t) => picked.has(t)) && counts.size > 0;
    const allChip = chip('', all ? 'none' : 'all', false);
    allChip.className = 'tag all';
    allChip.dataset['all'] = pre;
    box.append(allChip, ...[...counts].sort((x, y) => y[1] - x[1]).map(([t, c]) =>
      chip(t, `${t.slice(pre.length + 1)} ${c}`, picked.has(t))));
    d.append(sum, box);
    return d;
  });
  tagBox.replaceChildren(top, ...groups);
  tagSum.textContent = picked.size ? `tags: ${[...picked].join(', ')}` : `tags (${groups.length} groups)`;
}

function fillSelect(sel: HTMLSelectElement, label: string, values: readonly string[]) {
  sel.replaceChildren(new Option(label, ''), ...values.map((v) => new Option(v, v)));
}

// ------------------------------------------------------------ single view

async function show(id: string) {
  if (!catalogue.has(id)) {
    setStatus(`unknown id ${id}`);
    return;
  }
  setStatus(`loading ${id}…`);
  const t0 = performance.now();
  clearPlaced();
  const p = await place(id, Vector3.Zero());
  const entry = catalogue.get(id);
  single = { id, groups: [] };
  for (const li of list.children) li.classList.toggle('sel', (li as HTMLElement).dataset['id'] === id);
  const b = entry.bounds;
  if (b) frame(new Vector3(...b[0]), new Vector3(...b[1]));
  const desc = await catalogue.descriptor(id);
  const lodInfo = applyLods(p.root, desc, pixelsPerMetreAtOneMetre(camera.fov, engine.getRenderHeight()));
  await fillClips(id, entry);
  setUrl({ id });
  info.textContent = JSON.stringify(
    {
      id, kind: desc.kind, rev: desc.rev, processed: desc.processed, tags: desc.tags,
      size_m: b ? [fmt(b[1][0] - b[0][0]), fmt(height(b)), fmt(b[1][2] - b[0][2])] : null,
      render: desc.render, bounds: desc.bounds,
      rig: desc.rig ? { name: desc.rig.name, rest_differs: desc.rig.rest_differs } : undefined,
      lods: lodInfo.levels.map((l) => `${l.node}: ${desc.render.lods.find((x) => x.node === l.node)?.triangles} tris, ` +
        `error ${l.errorM} m, from ${l.switchM.toFixed(0)} m`),
      parts: desc.parts, clips: desc.clips?.map((c) => `${c.name} ${c.duration_s}s`), source: desc.source.file,
    },
    null, 1);
  setStatus(`${id} loaded in ${(performance.now() - t0).toFixed(0)} ms`);
  renderList();
}

/** Clips: an animset plays its own; a character gets the canonical animset of its rig, bound by joint name. */
async function fillClips(id: string, entry: CatalogueAsset) {
  clipSel.replaceChildren();
  if (entry.kind === 'prop') return;
  if (entry.kind === 'animset') {
    for (const g of placed[0]!.container.animationGroups) clipSel.add(new Option(g.name, g.name));
    return;
  }
  const rig = entry.tags.find((t) => t.startsWith('rig:'))?.slice(4);
  const setId = rig ? `kk.anim.rig_${rig}_general` : null;
  if (!setId || !catalogue.has(setId)) return;
  if (animset?.id !== setId) {
    animset = { id: setId, container: await container(setId) };
  }
  for (const g of animset.container.animationGroups) clipSel.add(new Option(`${g.name} (${setId})`, g.name));
  void id;
}

function play() {
  if (!single || !clipSel.value || placed.length === 0) return;
  single.groups.forEach((g) => g.dispose());
  single.groups = [];
  const p = placed[0]! as Placed & { groups?: AnimationGroup[] };
  if (catalogue.get(single.id).kind === 'animset') {
    p.groups?.forEach((g) => g.stop());
    p.groups?.find((g) => g.name === clipSel.value)?.start(true);
    return;
  }
  if (!animset) return;
  single.groups = bindClipsByName(animset.container, p.root, [clipSel.value]);
  single.groups[0]?.start(true);
}

// ------------------------------------------------------------ scale check

/** Up to `n` assets of a pack spread from smallest to tallest (one colour variant only, to avoid duplicates). */
function scaleSample(pack: string, n: number): string[] {
  const rows = catalogue.query({ tags: [`pack:${pack}`] }).filter(([, a]) => a.kind !== 'animset' && a.bounds);
  const variants = new Set(rows.map(([, a]) => a.tags.find((t) => t.startsWith('variant:'))).filter(Boolean));
  const keep = variants.size ? [...variants].sort()[0] : undefined;
  const pool = rows.filter(([, a]) => !keep || !a.tags.some((t) => t.startsWith('variant:')) || a.tags.includes(keep!));
  pool.sort((x, y) => height(x[1].bounds) - height(y[1].bounds));
  if (pool.length <= n) return pool.map(([id]) => id);
  return Array.from({ length: n }, (_, i) => pool[Math.round((i * (pool.length - 1)) / (n - 1))]![0]);
}

async function scaleCheck(pack: string) {
  setStatus(`scale check ${pack}…`);
  clearPlaced();
  clipSel.replaceChildren();
  // `with=<id>,<id>…` replaces the automatic spread (e.g. buildings with doors, to set a pack factor by eye).
  const chosen = (params.get('with') ?? '').split(',').filter((i) => i && catalogue.has(i));
  const ids = [...MANNEQUINS.filter((m) => catalogue.has(m)), ...(chosen.length ? chosen : scaleSample(pack, 12))];
  let x = 0;
  let maxH = 0;
  const rows: string[] = [];
  for (const id of ids) {
    const b = catalogue.get(id).bounds!;
    const w = b[1][0] - b[0][0];
    const at = new Vector3(x - b[0][0], 0, 0); // left edge of the bounds at x
    await place(id, at);
    rows.push(`${fmt(height(b)).padStart(6)} m  ${fmt(w).padStart(5)} × ${fmt(b[1][2] - b[0][2]).padStart(5)}  ${id}`);
    x += w + 0.5;
    maxH = Math.max(maxH, height(b));
  }
  frame(new Vector3(0, 0, -1), new Vector3(x, maxH, 1));
  camera.alpha = Math.PI / 2; // camera on +Z looking along -Z: the assets show their front (+Z), +X to the right
  camera.beta = Math.PI / 2.3;
  setUrl(chosen.length ? { scale: pack, with: chosen.join(',') } : { scale: pack });
  info.textContent = `scale check · pack ${pack} · 1 m grid · heights are bind-pose AABB tops\n` +
    `height   width × depth  id\n${rows.join('\n')}`;
  setStatus(`scale check ${pack}: ${ids.length} assets, row ${fmt(x)} m`);
}

// ------------------------------------------------------------ wiring

function setUrl(extra: Record<string, string>) {
  const p = new URLSearchParams();
  for (const k of ['assets', 'v']) {
    const v = params.get(k);
    if (v) p.set(k, v);
  }
  for (const [k, v] of Object.entries(extra)) p.set(k, v);
  history.replaceState(null, '', `?${p.toString()}`);
}

list.addEventListener('click', (ev) => {
  const id = (ev.target as HTMLElement).dataset['id'];
  if (id) void show(id).catch((e: unknown) => setStatus(String(e)));
});
// Up / down (also when the list has focus) select the previous / next asset instead of scrolling.
document.addEventListener('keydown', (ev) => {
  if (ev.key !== 'ArrowUp' && ev.key !== 'ArrowDown') return;
  const t = ev.target as HTMLElement;
  if (t === canvas || t instanceof HTMLSelectElement || (t instanceof HTMLInputElement && t !== search)) return; // canvas: camera keys
  const items = [...list.children] as HTMLElement[];
  if (!items.length) return;
  ev.preventDefault();
  const cur = items.findIndex((li) => li.classList.contains('sel'));
  const next = items[Math.min(items.length - 1, Math.max(0, cur < 0 ? 0 : cur + (ev.key === 'ArrowDown' ? 1 : -1)))]!;
  if (next.classList.contains('sel')) return;
  next.scrollIntoView({ block: 'nearest' });
  void show(next.dataset['id']!).catch((e: unknown) => setStatus(String(e)));
});
tagBox.addEventListener('click', (ev) => {
  const el = ev.target as HTMLElement;
  const pre = el.dataset['all'];
  if (pre) {
    // all / none: every value of the group (OR inside a group = "carries any `pre:` tag").
    const vals = [...el.parentElement!.querySelectorAll<HTMLElement>('[data-tag]')].map((c) => c.dataset['tag']!).filter(Boolean);
    const on = vals.every((t) => picked.has(t));
    for (const t of vals) on ? picked.delete(t) : picked.add(t);
    renderList();
    return;
  }
  const t = el.dataset['tag'];
  if (!t) return;
  if (picked.has(t)) picked.delete(t);
  else picked.add(t);
  renderList();
});
for (const el of [kindSel, packSel, variantSel, groupSel]) el.addEventListener('change', renderList);
search.addEventListener('input', renderList);
playBtn.addEventListener('click', play);
scaleBtn.addEventListener('click', () => {
  const pack = packSel.value || (single ? catalogue.get(single.id).tags.find((t) => t.startsWith('pack:'))?.slice(5) : '');
  if (pack) void scaleCheck(pack).catch((e: unknown) => setStatus(String(e)));
  else setStatus('pick a pack (or open an asset) first');
});
boundsChk.addEventListener('change', () => placed.forEach((p) => p.bounds && (p.bounds.isVisible = boundsChk.checked)));

// For automated checks (Playwright).
(window as unknown as { __viewer: unknown }).__viewer = {
  scene,
  get placed() { return placed; },
  get single() { return single; },
};

engine.runRenderLoop(() => scene.render());
window.addEventListener('resize', () => engine.resize());
setInterval(() => {
  perf.textContent = `${engine.getFps().toFixed(0)} fps · ${scene.getActiveMeshes().length} meshes · ` +
    `${Math.round(scene.getActiveIndices() / 3)} tris`;
}, 500);

(async () => {
  const v = params.get('v');
  // `?fetchbytes`: every read through an injected FetchBytes that records it (D26 check: window.__reads).
  const reads: string[] = [];
  (window as unknown as { __reads: string[] }).__reads = reads;
  const fetchBytes = params.has('fetchbytes')
    ? (url: string) => {
        reads.push(url);
        return networkFetchBytes(url);
      }
    : undefined;
  catalogue = await AssetCatalogue.load(ASSETS, { ...(v ? { version: Number(v) } : {}), ...(fetchBytes ? { fetchBytes } : {}) });
  fillSelect(kindSel, 'all kinds', KINDS);
  fillSelect(packSel, 'all packs', catalogue.tagValues('pack'));
  fillSelect(variantSel, 'all variants', catalogue.tagValues('variant'));
  fillSelect(groupSel, 'all groups', catalogue.tagValues('group'));
  renderList();
  const id = params.get('id');
  const scale = params.get('scale');
  if (scale) await scaleCheck(scale);
  else if (id) await show(id);
  else setStatus(`catalogue ${catalogue.version} from ${ASSETS}`);
})().catch((e: unknown) => setStatus(`failed: ${String(e)} (is 'asset serve' running on ${ASSETS}?)`));
