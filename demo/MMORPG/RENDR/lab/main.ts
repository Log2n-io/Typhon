/**
 * RENDR lab (R8): the static multi-draw core on ASSET kit pieces. N instances of a few forest families and their colour
 * variants (ASSET `variant_of` + `variant_uv_offset`) scattered on a grid, drawn through MultiDraw + StaticInstancePlugin:
 * one multi-draw call per class material and pass, whatever N and the variety.
 *
 * URL: `?n=` instances (default 2000) · `?families=` how many families (default 4) · `?variants=0` base only ·
 * `?ref=1` reference path: Babylon thin instances of the same templates (variants off; parity check, scripts/lab-check.mjs) ·
 * `?slots=16` start small (growth path) · `?tint=1` palette tints · `?shadows=0` · `?paused=1`.
 */
import '@babylonjs/loaders/glTF';
import {
  ArcRotateCamera,
  BoundingInfo,
  Color3,
  Color4,
  DirectionalLight,
  Engine,
  HemisphericLight,
  Matrix,
  Mesh,
  MeshBuilder,
  Scene,
  ShadowGenerator,
  StandardMaterial,
  Vector3,
  type Material,
} from '@babylonjs/core';
import { AssetCatalogue } from '@mmorpg/asset';
import { loadAssetContainer } from '@mmorpg/asset/babylon';
import { MultiDraw, STATIC_LAYOUT, StaticInstancePlugin, TINT_WHITE, multiDrawSupported, packTint, writeStaticYaw, type DrawSource, type FrameView } from '../src';

const q = new URLSearchParams(location.search);
const N = Math.max(1, Number(q.get('n') ?? 2000) || 2000);
const FAMILIES = Math.max(1, Number(q.get('families') ?? 4) || 4);
const VARIANTS = q.get('variants') !== '0';
const REF = q.get('ref') === '1';
const SHADOWS = q.get('shadows') !== '0';
const PAUSED = q.get('paused') === '1';
const TINT = q.get('tint') === '1';
/** `?tintmax=2`: the plugin's tint range (0.1.2); the same tints packed at the coarser step must render alike. */
const TINT_MAX = Number(q.get('tintmax') ?? 1) || 1;
/** `?slots=` initial instance slots (default: enough); a small value exercises the growth path. */
const SLOTS = Number(q.get('slots') ?? 0) || 0;
const hud = document.getElementById('hud') as HTMLDivElement;

interface Kit {
  readonly id: string;
  readonly meshes: Mesh[];
  /** The base texture's UV scale (variant offsets in texture-transform space are divided by it: they apply to raw UVs). */
  readonly uScale: number;
  readonly vScale: number;
  readonly radius: number;
}
interface Variant {
  readonly kit: Kit;
  readonly uOff: number;
  readonly vOff: number;
}

const canvas = document.getElementById('c') as HTMLCanvasElement;
// alpha: false = opaque canvas (alpha written by a shader is not composited over the page: halos readPixels cannot see)
const engine = new Engine(canvas, true, { preserveDrawingBuffer: true, stencil: false, alpha: false });
const scene = new Scene(engine);
scene.useRightHandedSystem = true; // D12, before anything is loaded
scene.clearColor = new Color4(0.55, 0.65, 0.75, 1);
const camera = new ArcRotateCamera('cam', -Math.PI / 2, 1.0, 70, new Vector3(0, 0, 0), scene);
camera.attachControl(canvas, true);
camera.maxZ = 2000;
new HemisphericLight('sky', new Vector3(0, 1, 0), scene).intensity = 0.6;
const sun = new DirectionalLight('sun', new Vector3(-0.4, -1, -0.6).normalize(), scene);
sun.position = new Vector3(40, 80, 60);
sun.intensity = 1.5;
const shadows = SHADOWS ? new ShadowGenerator(2048, sun) : null;
if (shadows) {
  shadows.usePercentageCloserFiltering = true;
  shadows.filteringQuality = ShadowGenerator.QUALITY_LOW;
  shadows.bias = 0.0005;
}

/** A kit template from a published prop: its level-0 meshes, world transform baked, at the origin, not drawn themselves. */
async function kit(cat: AssetCatalogue, id: string): Promise<Kit> {
  const c = await loadAssetContainer(scene, cat, id);
  c.addAllToScene();
  const meshes: Mesh[] = [];
  let r = 0.5;
  let uScale = 1;
  let vScale = 1;
  for (const m of c.meshes) {
    if (!(m instanceof Mesh) || m.getTotalVertices() === 0 || !m.isVisible || !m.isEnabled()) {
      continue; // LOD groups other than 0 are hidden by the loader
    }
    const w = m.computeWorldMatrix(true).clone();
    const t = m.clone(`${id}:${m.name}`, null, true, false) as Mesh;
    t.makeGeometryUnique();
    t.parent = null;
    t.position.setAll(0);
    t.rotationQuaternion = null;
    t.rotation.setAll(0);
    t.scaling.setAll(1);
    t.bakeTransformIntoVertices(w);
    t.setEnabled(false); // drawn by MultiDraw (or by the reference path's thin instances)
    const bb = t.getBoundingInfo().boundingSphere;
    r = Math.max(r, bb.radius);
    const tex = (t.material as unknown as { albedoTexture?: { uScale: number; vScale: number } | null } | null)?.albedoTexture;
    if (tex) {
      uScale = tex.uScale || 1;
      vScale = tex.vScale || 1;
    }
    meshes.push(t);
  }
  for (const n of c.rootNodes) {
    n.setEnabled(false);
  }
  return { id, meshes, uScale, vScale, radius: r };
}

async function main(): Promise<void> {
  const cat = await AssetCatalogue.load(`${location.origin}/assets/`);
  // families with colour variants (forest props first), base + its variants
  const byBase = new Map<string, { id: string; off: readonly [number, number] }[]>();
  for (const [id, a] of cat.query({ kind: 'prop' })) {
    if (a.variant_of && a.variant_uv_offset) {
      const list = byBase.get(a.variant_of) ?? byBase.set(a.variant_of, []).get(a.variant_of);
      list?.push({ id, off: a.variant_uv_offset });
    }
  }
  const bases = [...byBase.keys()].filter((b) => cat.has(b)).sort((a, b) => Number(!a.includes('forest')) - Number(!b.includes('forest')) || a.localeCompare(b));
  const picked = bases.filter((_, i) => i % Math.max(1, Math.floor(bases.length / FAMILIES)) === 0).slice(0, FAMILIES);
  const kits = await Promise.all(picked.map((b) => kit(cat, b)));
  const variants: Variant[] = [];
  kits.forEach((k, i) => {
    variants.push({ kit: k, uOff: 0, vOff: 0 });
    if (VARIANTS && !REF) {
      for (const v of byBase.get(picked[i] as string) ?? []) {
        variants.push({ kit: k, uOff: v.off[0], vOff: v.off[1] }); // post-transform UV space, as published
      }
    }
  });
  // placements: a jittered grid, deterministic
  const side = Math.ceil(Math.sqrt(N));
  const spacing = 4;
  const rnd = (i: number): number => {
    const x = Math.sin(i * 12.9898 + 78.233) * 43758.5453;
    return x - Math.floor(x);
  };
  const inst = Array.from({ length: N }, (_, i) => ({
    v: variants[Math.floor(rnd(i * 3) * variants.length)] as Variant,
    x: ((i % side) - side / 2 + rnd(i * 5) * 0.6) * spacing,
    z: (Math.floor(i / side) - side / 2 + rnd(i * 7) * 0.6) * spacing,
    yaw: rnd(i * 11) * Math.PI * 2,
    s: 0.8 + rnd(i * 13) * 0.4,
    // `?tint=1`: per-instance palette tints (TERRA's biome tints), packed RGB
    tint: TINT ? packTint(0.75 + rnd(i * 17) * 0.25, 0.75 + rnd(i * 19) * 0.25, 0.6 + rnd(i * 23) * 0.4, TINT_MAX) : TINT_WHITE,
  }));
  const half = (side * spacing) / 2 + 10;
  const ground = MeshBuilder.CreateGround('ground', { width: half * 2, height: half * 2 }, scene);
  const gm = new StandardMaterial('ground', scene);
  gm.diffuseColor = new Color3(0.42, 0.5, 0.36);
  gm.specularColor = Color3.Black();
  ground.material = gm;
  ground.receiveShadows = true;
  camera.radius = half * 1.2;

  let mode = '';
  let md: MultiDraw<Kit> | null = null;
  if (REF || !multiDrawSupported(scene)) {
    // reference path: one thin-instanced mesh per template mesh (draws ∝ templates)
    mode = REF ? 'reference (thin instances)' : 'reference (no WEBGL_multi_draw)';
    const per = new Map<Kit, Float32Array[]>();
    for (const it of inst) {
      // row vectors: scale, then yaw, then translation (the same placement writeStaticYaw writes)
      const m = Matrix.Scaling(it.s, it.s, it.s).multiply(Matrix.RotationY(it.yaw)).multiply(Matrix.Translation(it.x, 0, it.z));
      const list = per.get(it.v.kit) ?? per.set(it.v.kit, []).get(it.v.kit);
      list?.push(Float32Array.from(m.asArray()));
    }
    for (const [k, list] of per) {
      const buf = new Float32Array(list.length * 16);
      list.forEach((m, i) => buf.set(m, i * 16));
      for (const m of k.meshes) {
        m.setEnabled(true);
        m.thinInstanceSetBuffer('matrix', buf, 16, true);
        // the same draw box as the multi-draw path (else the light fits its shadow frustum to the origin, or differently)
        m.setBoundingInfo(new BoundingInfo(new Vector3(-half, 0, -half), new Vector3(half, 20, half)));
        m.receiveShadows = true;
        m.alwaysSelectAsActiveMesh = true;
        shadows?.addShadowCaster(m, false);
      }
    }
  } else {
    mode = 'multi-draw (RENDR)';
    const plugged = new Set<Material>();
    for (const k of kits) {
      for (const m of k.meshes) {
        const mat = m.material;
        if (mat && !plugged.has(mat)) {
          new StaticInstancePlugin(mat, STATIC_LAYOUT, { tintMax: TINT_MAX });
          plugged.add(mat);
        }
      }
    }
    md = new MultiDraw<Kit>(scene, {
      templates: kits,
      layout: STATIC_LAYOUT,
      slots: SLOTS > 0 ? SLOTS : N * Math.max(...kits.map((k) => k.meshes.length)),
      attributes: [['position', 3], ['normal', 3], ['uv', 2]],
      groupKey: (p) => String(p.mat.uniqueId),
      shadows,
      bounds: [new Vector3(-half, 0, -half), new Vector3(half, 20, half)],
    });
    // the frame view: every instance is visible and casts (a lab: no culling); per kit, the instances' indices
    const byKit = new Map<Kit, number[]>();
    inst.forEach((it, i) => (byKit.get(it.v.kit) ?? byKit.set(it.v.kit, []).get(it.v.kit))?.push(i));
    const views = new Map<Kit, FrameView>();
    for (const [k, list] of byKit) {
      views.set(k, { count: list.length, casts: new Uint8Array(list.length).fill(1), recv: new Uint8Array(list.length).fill(1), indexed: false, refs: new Int32Array(0) });
    }
    const src: DrawSource<Kit> = {
      frame: (t) => views.get(t) ?? null,
      write: (t, i, dst, o) => {
        const it = inst[(byKit.get(t) as number[])[i] as number] as (typeof inst)[number];
        writeStaticYaw(dst, o, it.x, 0, it.z, it.yaw, it.s, it.v.uOff, it.v.vOff, it.tint);
      },
    };
    const multi = md;
    md.update(src); // static scene: packed once
    if (!PAUSED) {
      scene.onBeforeRenderObservable.add(() => multi.update(src)); // the per-frame cost a moving scene pays
    }
  }
  const frames: number[] = [];
  let last = performance.now();
  scene.onAfterRenderObservable.add(() => {
    const now = performance.now();
    frames.push(now - last);
    last = now;
    if (frames.length > 60) {
      frames.shift();
    }
  });
  (window as unknown as { __rendr: unknown }).__rendr = {
    ready: true,
    scene,
    md: () => md,
    probe: () => ({
      mode,
      instances: N,
      families: kits.length,
      variants: variants.length,
      multiCalls: md?.lastCalls ?? 0,
      subDraws: md?.lastSubDraws ?? 0,
      dropped: md?.lastDropped ?? 0,
      grows: md?.grows ?? 0,
      slots: md?.capacity.slots ?? 0,
      shadowInstances: md?.lastShadowInstances ?? 0,
      drawCalls: (engine as unknown as { _drawCalls?: { current: number } })._drawCalls?.current ?? 0,
      frameMs: frames.length ? [...frames].sort((a, b) => a - b)[frames.length >> 1] : 0,
    }),
  };
  engine.runRenderLoop(() => {
    scene.render();
    const p = ((window as unknown as { __rendr: { probe(): Record<string, unknown> } }).__rendr).probe();
    hud.textContent = `${String(p['mode'])}\n${String(N)} instances · ${String(kits.length)} families · ${String(variants.length)} variants\nmulti-draw calls ${String(p['multiCalls'])} (${String(p['subDraws'])} sub-draws) · dropped ${String(p['dropped'])}\nframe ${Number(p['frameMs']).toFixed(1)} ms`;
  });
  window.addEventListener('resize', () => engine.resize());
}

main().catch((e: unknown) => {
  hud.textContent = `error: ${e instanceof Error ? e.message : String(e)}`;
  console.error(e);
});
