// Kit meshes on RENDR's static multi-draw core (item 1): draws ∝ texture atlases, not models × LOD levels × variants.
//  - ASSET packs every asset into a shared atlas through its own KHR_texture_transform: 87 kit materials in the default view
//    resolve to 5 atlases, identical but for that transform (measured 2026-11-07). Each template's UVs get its material's
//    texture matrix baked in (uv' = M·(u, v, 1, 0)) and the template takes ONE shared material per atlas (identity
//    transform): one MultiDraw group, one draw, per atlas. Variant offsets apply after the transform (ASSET's rule), so they
//    stay correct on baked UVs.
//  - Templates arrive lazily (asset loads): a group's MultiDraw is rebuilt at the next flush when its template set changed
//    (forest group, 183 templates / 46k vertices: 1.5 ms median with RENDR 0.1.2's typed-array merge, 11 ms before). A
//    template is `live` once merged; the caller draws a placeholder until then (an unmerged template draws nothing) and
//    rebuilds once more when `merged` says a flush made templates live.
//  - Instances are kept per template between flushes (20 floats each: STATIC_LAYOUT), relative to a floating origin set on
//    the class meshes (D6).
//  - Tints above 1 (props ±10 % brightness × warm 4 %, grass accents 1.1): RENDR's tintMax (0.1.2) at TINT_MAX on both sides.

import { type Material, type Mesh, PBRMaterial, type Scene, StandardMaterial, type Texture, VertexBuffer } from '@babylonjs/core';
import { type FrameView, MultiDraw, STATIC_LAYOUT, StaticInstancePlugin, multiDrawSupported, packTint } from '@mmorpg/rendr';

/** Tint range of RENDR's packed 24-bit tint: each channel 0…TINT_MAX in 255 steps (0.8 % at 2). */
export const TINT_MAX = 2;

/** One drawable mesh (a LOD level's mesh) and its instances since the last begin(). */
export interface KitTemplate {
  readonly meshes: readonly Mesh[];
  readonly group: string;
  /** Merged into its group's MultiDraw: instances put before that are not drawn. */
  live: boolean;
  count: number;
  data: Float32Array; // 20 floats per instance (STATIC_LAYOUT)
  view: FrameView;
}

interface Group {
  readonly material: Material;
  readonly templates: KitTemplate[];
  md: MultiDraw<KitTemplate> | null;
  dirty: boolean;
  slots: number;
}

const F = 20; // floats per instance

/** The albedo / diffuse texture whose transform is baked, or null. */
function albedoOf(m: Material | null): Texture | null {
  if (m instanceof PBRMaterial) return m.albedoTexture as Texture | null;
  if (m instanceof StandardMaterial) return m.diffuseTexture as Texture | null;
  return null;
}

/** Everything that must match for two materials to share a draw, the texture transform excepted. */
function atlasKey(m: Material, tex: Texture | null, mesh: Mesh): string {
  if (!tex) return `mat:${m.uniqueId}`;
  const p = m instanceof PBRMaterial ? m : null;
  return [m.getClassName(), tex.url ?? tex.name, tex.coordinatesIndex, tex.wrapU, tex.wrapV, tex.invertY ? 1 : 0, m.backFaceCulling ? 1 : 0,
    m.needAlphaBlending() ? 1 : 0, m.needAlphaTesting() ? 1 : 0, m.alpha, mesh.sideOrientation,
    p ? `${p.metallic ?? 1}|${(p.roughness ?? 1).toFixed(3)}|${p.albedoColor.toHexString()}|${p.emissiveColor.toHexString()}` : '',
    p ? `${p.bumpTexture ? 1 : 0}${p.metallicTexture ? 1 : 0}${p.ambientTexture ? 1 : 0}${p.emissiveTexture ? 1 : 0}${p.unlit ? 1 : 0}` : ''].join('|');
}

/** Bakes the texture's matrix into the mesh's UVs (rotation included): uv' = M·(u, v, 1, 0), row-vector layout. */
function bakeUv(mesh: Mesh, tex: Texture): void {
  const uv = mesh.getVerticesData(VertexBuffer.UVKind);
  if (!uv) return;
  mesh.setVerticesData(VertexBuffer.UVKind, bakeUvArray(uv, tex.getTextureMatrix().asArray()), false, 2);
}

/** uv' = M·(u, v, 1, 0) for each pair, M = a Babylon texture matrix (row-vector layout, as the shader applies it). Pure. */
export function bakeUvArray(uv: ArrayLike<number>, m: ArrayLike<number>): Float32Array {
  const out = new Float32Array(uv.length);
  for (let i = 0; i < uv.length; i += 2) {
    const u = uv[i]!, v = uv[i + 1]!;
    out[i] = u * m[0]! + v * m[4]! + m[8]!;
    out[i + 1] = u * m[1]! + v * m[5]! + m[9]!;
  }
  return out;
}

/** Kit meshes drawn through RENDR's MultiDraw, one group (one draw) per atlas. */
export class KitDraw {
  readonly supported: boolean;
  private readonly scene: Scene;
  private readonly groups = new Map<string, Group>();
  private readonly name: string;
  /** Groups that drew at the last flush (draw calls = this, no shadows). */
  draws = 0;
  /** MultiDraw rebuilds (a group's template set changed) and instances dropped by RENDR (must stay 0). */
  rebuilds = 0;
  dropped = 0;
  /** The last flush merged new templates (now live): the caller rebuilds once more to draw them instead of placeholders. */
  merged = false;

  constructor(scene: Scene, name: string) {
    this.scene = scene;
    this.name = name;
    this.supported = multiDrawSupported(scene);
    if (!this.supported) console.error('[TERRA] WEBGL_multi_draw unavailable: kit meshes are not drawn (no per-template fallback)');
  }

  /**
   * Registers a mesh (its own geometry, transforms baked, at the origin): bakes its texture transform into its UVs, moves it
   * onto its atlas's shared material and hides it (MultiDraw draws it). The mesh's own material is left to its owner.
   */
  add(mesh: Mesh): KitTemplate {
    const mat = mesh.material;
    if (!mat) throw new Error(`kit mesh ${mesh.name} has no material`);
    const tex = albedoOf(mat);
    const key = atlasKey(mat, tex, mesh);
    let g = this.groups.get(key);
    if (!g) {
      g = { material: this.sharedMaterial(mat, tex), templates: [], md: null, dirty: true, slots: 256 };
      this.groups.set(key, g);
    }
    if (tex) bakeUv(mesh, tex);
    mesh.material = g.material;
    mesh.isPickable = false;
    mesh.setEnabled(false);
    const t: KitTemplate = {
      meshes: [mesh], group: key, live: false, count: 0, data: new Float32Array(F * 64),
      view: { count: 0, casts: new Uint8Array(64), recv: new Uint8Array(64), indexed: false, refs: new Int32Array(0) },
    };
    g.templates.push(t);
    g.dirty = true;
    return t;
  }

  /** The atlas's material: the first member's, cloned, its albedo at identity transform, with the instance plugin. */
  private sharedMaterial(first: Material, tex: Texture | null): Material {
    const m = first.clone(`${this.name}:atlas${this.groups.size}`) ?? first;
    const t = albedoOf(m);
    if (tex && t) {
      const own = t === tex ? (tex.clone() as Texture) : t; // a clone shares the GPU texture
      own.uScale = own.vScale = 1;
      own.uOffset = own.vOffset = 0;
      own.uAng = own.vAng = own.wAng = 0;
      if (m instanceof PBRMaterial) m.albedoTexture = own;
      else if (m instanceof StandardMaterial) m.diffuseTexture = own;
    }
    new StaticInstancePlugin(m, STATIC_LAYOUT, { tintMax: TINT_MAX });
    return m;
  }

  /** Clears every template's instances (start of a rebuild). */
  begin(): void {
    for (const g of this.groups.values()) for (const t of g.templates) t.count = 0;
  }

  /**
   * Appends one instance: row-major S · R_y · T (Babylon row vectors) with uniform scale s, translation (x, y, z) relative to
   * the flush origin, albedo UV offset (du, dv), tint 0…TINT_MAX.
   */
  put(t: KitTemplate, x: number, y: number, z: number, cy: number, sn: number, s: number, du: number, dv: number, r: number, g: number, b: number): void {
    const at = t.count * F;
    if (at + F > t.data.length) {
      const grown = new Float32Array(t.data.length * 2);
      grown.set(t.data);
      t.data = grown;
      const n = grown.length / F;
      t.view = { count: 0, casts: new Uint8Array(n), recv: new Uint8Array(n), indexed: false, refs: t.view.refs };
    }
    const d = t.data;
    d[at] = s * cy; d[at + 1] = 0; d[at + 2] = -s * sn; d[at + 3] = 0;
    d[at + 4] = 0; d[at + 5] = s; d[at + 6] = 0; d[at + 7] = 0;
    d[at + 8] = s * sn; d[at + 9] = 0; d[at + 10] = s * cy; d[at + 11] = 0;
    d[at + 12] = x; d[at + 13] = y; d[at + 14] = z; d[at + 15] = 1;
    d[at + 16] = du;
    d[at + 17] = dv;
    d[at + 18] = packTint(r, g, b, TINT_MAX);
    d[at + 19] = 0;
    t.count++;
  }

  private readonly frame = (t: KitTemplate): FrameView | null => {
    if (t.count === 0) return null;
    t.view.count = t.count;
    return t.view;
  };

  private readonly write = (t: KitTemplate, i: number, dst: Float32Array, o: number): void => {
    dst.set(t.data.subarray(i * F, i * F + F), o);
  };

  private readonly source = { frame: this.frame, write: this.write };

  /** Packs and uploads every group (rebuilding those whose template set changed); class meshes sit at (ox, 0, oz). */
  flush(ox: number, oz: number): number {
    if (!this.supported) return 0;
    let draws = 0, dropped = 0, merged = false;
    for (const [key, g] of this.groups) {
      let n = 0;
      for (const t of g.templates) n += t.count;
      if (g.dirty) {
        if (g.md) g.slots = Math.max(g.slots, g.md.capacity.slots);
        g.md?.dispose();
        g.md = new MultiDraw<KitTemplate>(this.scene, {
          templates: g.templates,
          layout: STATIC_LAYOUT,
          slots: Math.max(g.slots, n),
          attributes: [['position', 3], ['normal', 3], ['uv', 2]],
          groupKey: () => key,
        });
        g.dirty = false;
        for (const t of g.templates) t.live = true;
        merged = true;
        this.rebuilds++;
      }
      if (!g.md) continue;
      g.md.update(this.source);
      for (const m of g.md.meshes) m.position.set(ox, 0, oz);
      dropped += g.md.lastDropped;
      if (n > 0) draws++;
    }
    this.draws = draws;
    this.dropped = dropped;
    this.merged = merged;
    return draws;
  }

  /** Multi-draw calls and instances drawn last frame (RENDR's counters). */
  stats(): { calls: number; instances: number; triangles: number; groups: number } {
    let calls = 0, instances = 0, triangles = 0;
    for (const g of this.groups.values()) {
      if (!g.md) continue;
      calls += g.md.lastCalls;
      instances += g.md.lastInstances;
      triangles += g.md.lastTriangles;
    }
    return { calls, instances, triangles, groups: this.groups.size };
  }
}
