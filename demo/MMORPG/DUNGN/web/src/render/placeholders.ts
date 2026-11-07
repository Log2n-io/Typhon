// Placeholder renderer (M0–M3): one merged box mesh per (asset, level), placed with thin instances.
// Boxes come from the bundle's asset table (ph.* entries carry their boxes). MeshBuilder boxes are wound correctly
// for a right-handed scene by Babylon itself (D12: no hand-built triangles here).

import { Color3, Matrix, Mesh, MeshBuilder, Quaternion, type Scene, StandardMaterial, Vector3, VertexBuffer, VertexData } from '@babylonjs/core';
import type { FlameSource } from './flames';
import type { Manifest } from '../api';
import { type GridPiece, slotAnchor, type TilesBin } from '../bundle/codec';
import type { KitLibrary } from './kit';

const FAMILY_COLOURS: Record<string, Color3> = {
  floor: new Color3(0.42, 0.4, 0.37),
  wall: new Color3(0.62, 0.6, 0.66),
  joint: new Color3(0.85, 0.55, 0.3),
  door: new Color3(0.35, 0.75, 0.4),
  gate: new Color3(0.9, 0.7, 0.2),
  arch: new Color3(0.35, 0.75, 0.85),
  window: new Color3(0.55, 0.65, 0.9),
  secret: new Color3(0.85, 0.35, 0.8),
  floor_dirt: new Color3(0.45, 0.33, 0.22),
  floor_wood: new Color3(0.6, 0.45, 0.28),
  scaffold: new Color3(0.55, 0.42, 0.3),
  stairs: new Color3(0.5, 0.5, 0.55),
  prop: new Color3(0.35, 0.55, 0.75),
  loot: new Color3(0.95, 0.8, 0.2),
  light: new Color3(1.0, 0.45, 0.1),
};

function family(a: Manifest['assets'][number]): string {
  if (a.id.includes('torch')) return 'light';
  if (a.id.includes('chest') || a.id.includes('coin')) return 'loot';
  if (a.id.includes('floor_dirt')) return 'floor_dirt';
  if (a.id.includes('floor_wood')) return 'floor_wood';
  if (a.id.includes('scaffold')) return 'scaffold';
  if (a.id === 'ph.floor') return 'floor';
  if (a.id === 'ph.stairs') return 'stairs';
  if (a.anchor === 'cell_centre' || (a.anchor === 'edge_mid' && a.serves === 'none')) return 'prop';
  if (a.anchor === 'vertex') return 'joint';
  return a.serves in FAMILY_COLOURS ? a.serves : 'wall';
}

export interface RenderStats {
  meshes: number;
  instances: number;
  triangles: number;
  gpuBytes: number;
}

export class PlaceholderRenderer {
  private readonly scene: Scene;
  private meshes: { mesh: Mesh; level: number; ceiling?: boolean }[] = [];
  private levelCut = 0;
  private ceilings = false;
  private readonly materials = new Map<string, StandardMaterial>();
  stats: RenderStats = { meshes: 0, instances: 0, triangles: 0, gpuBytes: 0 };

  constructor(scene: Scene) {
    this.scene = scene;
  }

  private generation = 0;
  /** Kit flame points of the last bundle (emitting free pieces: torches, candles), for the flame sprites. */
  flames: FlameSource[] = [];
  /** Kit only: grid structure baked into one static mesh per level (default, M5); false = thin instances (`?merge=0`). */
  merge = true;

  /**
   * Builds the bundle's meshes: placeholder assets from their boxes, kit assets from KitLibrary templates (cloned, so
   * geometry and the shared material are reused). A newer call supersedes an older one still loading GLBs; returns false
   * when superseded (nothing built for this call).
   */
  async setBundle(m: Manifest, pieces: GridPiece[], free: TilesBin['free'] = [], kit: KitLibrary | null = null): Promise<boolean> {
    const gen = ++this.generation;
    if (kit && m.catalogue_version > 0) await kit.use(m.catalogue_version);
    if (gen !== this.generation) return false;
    this.dispose();
    const flames: FlameSource[] = [];
    // Grid pieces at their slot anchor; free pieces (dressing, wall mounts) at their stored position. Both: yaw = rot·90°.
    type Placed = { pos: [number, number, number]; rot: number };
    const byKey = new Map<string, Placed[]>();
    // Keys: grid (structure) pieces 'g', ceiling tiles 'c' (own meshes: shown only at walk height), free pieces (props,
    // mounts) 'f'; `merge` bakes only the structure.
    const push = (asset: number, level: number, p: Placed, kind: 'g' | 'c' | 'f' = 'g') => {
      const key = `${asset}/${level}/${kind}`;
      let list = byKey.get(key);
      if (!list) byKey.set(key, (list = []));
      list.push(p);
    };
    for (const p of pieces) {
      // Slot anchor + the asset's anchor offset rotated with the piece (stairs: origin 2 m towards their top).
      const [ax, ay, az] = slotAnchor(p, m.frame.cell_m, m.frame.level_m, m.frame.origin);
      const off = m.assets[p.asset]?.anchor_offset ?? [0, 0, 0];
      const c = [1, 0, -1, 0][p.rot & 3]!;
      const s = [0, 1, 0, -1][p.rot & 3]!;
      const kind = m.assets[p.asset]?.layer === 'ceiling' ? 'c' : 'g';
      push(p.asset, p.level, { pos: [ax + off[0]! * c + off[2]! * s, ay + off[1]!, az - off[0]! * s + off[2]! * c], rot: p.rot }, kind);
    }
    const o = m.frame.origin;
    for (const f of free) {
      // The room's level, never guessed from height (a torch 2 m up would round to the level above).
      const level = m.rooms[f.room - 1]?.level ?? 0;
      push(f.asset, level, { pos: [o[0]! + f.x, o[1]! + f.y, o[2]! + f.z], rot: f.rot }, 'f');
    }

    const stats: RenderStats = { meshes: 0, instances: 0, triangles: 0, gpuBytes: 0 };
    const merged = new MergedStructure();
    const up = Vector3.Up();
    const one = Vector3.One();
    for (const [key, list] of byKey) {
      const [a, l, kind] = key.split('/');
      const assetIdx = Number(a);
      const level = Number(l);
      const asset = m.assets[assetIdx];
      if (!asset) continue;
      if (this.merge && kind === 'g' && kit && asset.boxes.length === 0) {
        const template = await kit.template(asset.id);
        if (gen !== this.generation) return false;
        if (template) merged.add(level, template, list);
        continue;
      }
      let mesh: Mesh;
      if (asset.boxes.length > 0) {
        mesh = this.buildMesh(asset, `${asset.id}@L${level}`);
      } else {
        const template = kit ? await kit.template(asset.id) : null;
        if (gen !== this.generation) return false; // superseded while loading
        if (!template) continue;
        mesh = template.clone(`${asset.id}@L${level}`, null, true, false) as Mesh;
        // Own geometry per clone: thin-instance matrices live on the geometry, so clones sharing it would all draw with
        // the last level's instance buffer (pieces of one level drawn at another level's positions).
        mesh.makeGeometryUnique();
        mesh.setEnabled(true);
      }
      const matrices = new Float32Array(list.length * 16);
      const tmp = new Matrix();
      list.forEach((p, k) => {
        // yaw = rot·90° about +Y; in the right-handed frame a quarter turn maps +Z → +X (glTF convention).
        Matrix.ComposeToRef(one, Quaternion.RotationAxis(up, (p.rot * Math.PI) / 2), new Vector3(p.pos[0], p.pos[1], p.pos[2]), tmp);
        tmp.copyToArray(matrices, k * 16);
      });
      mesh.thinInstanceSetBuffer('matrix', matrices, 16, true);
      if (kind === 'f' && kit && asset.boxes.length === 0) {
        const light = await kit.light(asset.id);
        if (gen !== this.generation) return false;
        if (light) {
          // Flame point in the asset frame, rotated with the piece (yaw rot·90°, +Z → +X) and placed at its position.
          const [lx, ly, lz] = light.pos as [number, number, number];
          const size = asset.id.includes('candle') ? 0.14 : ly > 2 ? 0.6 : 0.5; // wick, scaffold torch, torch head
          for (const p of list) {
            const c = [1, 0, -1, 0][p.rot & 3]!;
            const s = [0, 1, 0, -1][p.rot & 3]!;
            flames.push({
              pos: [p.pos[0] + lx * c + lz * s, p.pos[1] + ly, p.pos[2] - lx * s + lz * c],
              level,
              color: light.color as [number, number, number],
              size,
            });
          }
        }
      }
      // Bounds must enclose every instance, or the mesh is frustum-culled whenever its template origin is off-screen.
      mesh.thinInstanceRefreshBoundingInfo(false);
      this.meshes.push({ mesh, level, ceiling: kind === 'c' });

      const tris = (mesh.getTotalIndices() / 3) * list.length;
      stats.meshes++;
      stats.instances += list.length;
      stats.triangles += tris;
      stats.gpuBytes += mesh.getTotalVertices() * 32 + mesh.getTotalIndices() * 4 + matrices.byteLength; // pos + normal + uv
    }
    for (const { level, mesh, instances } of merged.build(this.scene)) {
      this.meshes.push({ mesh, level });
      stats.meshes++;
      stats.instances += instances;
      stats.triangles += mesh.getTotalIndices() / 3;
      stats.gpuBytes += mesh.getTotalVertices() * 32 + mesh.getTotalIndices() * 4;
    }
    this.stats = stats;
    this.flames = flames;
    this.apply();
    return true;
  }

  /** Level cut-away for the orbit view: hides the levels above (shallower than) the selected one. */
  setLevelCut(selected: number): void {
    this.levelCut = selected;
    this.apply();
  }

  /** Ceiling tiles: shown at walk height (first / third person), hidden when looking from above (orbit, map). */
  setCeilings(visible: boolean): void {
    this.ceilings = visible;
    this.apply();
  }

  private apply(): void {
    for (const { mesh, level, ceiling } of this.meshes) mesh.setEnabled(level >= this.levelCut && (!ceiling || this.ceilings));
  }

  private buildMesh(asset: Manifest['assets'][number], name: string): Mesh {
    const parts = asset.boxes.map((b, k) => {
      const [min, max] = b as [number[], number[]];
      const box = MeshBuilder.CreateBox(
        `${name}#${k}`,
        { width: max[0]! - min[0]!, height: max[1]! - min[1]!, depth: max[2]! - min[2]! },
        this.scene,
      );
      box.position.set((min[0]! + max[0]!) / 2, (min[1]! + max[1]!) / 2, (min[2]! + max[2]!) / 2);
      return box;
    });
    const mesh = parts.length === 1 ? parts[0]! : Mesh.MergeMeshes(parts, true, true)!;
    if (parts.length === 1) mesh.bakeCurrentTransformIntoVertices();
    mesh.name = name;
    mesh.material = this.material(family(asset));
    mesh.isPickable = false;
    return mesh;
  }

  private material(fam: string): StandardMaterial {
    let mat = this.materials.get(fam);
    if (!mat) {
      mat = new StandardMaterial(`ph-${fam}`, this.scene);
      mat.diffuseColor = FAMILY_COLOURS[fam] ?? Color3.Gray();
      mat.specularColor = Color3.Black();
      if (fam === 'light') mat.emissiveColor = FAMILY_COLOURS[fam]!;
      this.materials.set(fam, mat);
    }
    return mat;
  }

  private dispose(): void {
    for (const { mesh } of this.meshes) mesh.dispose();
    this.meshes = [];
  }
}


/**
 * Structure pieces baked per level into static meshes (the D21 "merged" arm): template geometry × instance matrix. One
 * mesh per (level, material): the Dungeon Pack is one atlas, but the cave walls use the forest atlas and a colour variant
 * is its own material (UV offset), so a single bucket would draw every piece with the first template's texture.
 */
class MergedStructure {
  private readonly levels = new Map<string, { level: number; parts: { data: VertexData; m: Matrix[] }[]; material: Mesh['material']; side: number; instances: number }>();
  private readonly cache = new Map<Mesh, VertexData>();

  add(level: number, template: Mesh, list: { pos: [number, number, number]; rot: number }[]): void {
    let data = this.cache.get(template);
    if (!data) {
      data = VertexData.ExtractFromMesh(template, true, true);
      this.cache.set(template, data);
    }
    const key = `${level}|${template.material?.uniqueId ?? -1}|${template.sideOrientation}`;
    let lv = this.levels.get(key);
    // Side orientation travels with the template (the glTF loader sets CCW in a right-handed scene); a new Mesh defaults
    // to the other winding, which culls every front face.
    if (!lv) this.levels.set(key, (lv = { level, parts: [], material: template.material, side: template.sideOrientation, instances: 0 }));
    const up = Vector3.Up();
    lv.parts.push({ data, m: list.map((p) => Matrix.Compose(Vector3.One(), Quaternion.RotationAxis(up, (p.rot * Math.PI) / 2), new Vector3(...p.pos))) });
    lv.instances += list.length;
  }

  build(scene: Scene): { level: number; mesh: Mesh; instances: number }[] {
    const out: { level: number; mesh: Mesh; instances: number }[] = [];
    for (const lv of this.levels.values()) {
      const level = lv.level;
      let nv = 0;
      let ni = 0;
      for (const p of lv.parts) {
        nv += (p.data.positions!.length / 3) * p.m.length;
        ni += p.data.indices!.length * p.m.length;
      }
      const pos = new Float32Array(nv * 3);
      const nrm = new Float32Array(nv * 3);
      const uv = new Float32Array(nv * 2);
      const idx = new Uint32Array(ni);
      const t = new Vector3();
      let v = 0;
      let i = 0;
      for (const p of lv.parts) {
        const sp = p.data.positions!;
        const sn = p.data.normals!;
        const su = p.data.uvs ?? null; // a template without UVs merges with zero UVs, never a crash
        const si = p.data.indices!;
        const count = sp.length / 3;
        for (const m of p.m) {
          for (let k = 0; k < count; k++) {
            Vector3.TransformCoordinatesFromFloatsToRef(sp[k * 3]!, sp[k * 3 + 1]!, sp[k * 3 + 2]!, m, t);
            pos[(v + k) * 3] = t.x;
            pos[(v + k) * 3 + 1] = t.y;
            pos[(v + k) * 3 + 2] = t.z;
            Vector3.TransformNormalFromFloatsToRef(sn[k * 3]!, sn[k * 3 + 1]!, sn[k * 3 + 2]!, m, t);
            nrm[(v + k) * 3] = t.x;
            nrm[(v + k) * 3 + 1] = t.y;
            nrm[(v + k) * 3 + 2] = t.z;
            uv[(v + k) * 2] = su ? su[k * 2]! : 0;
            uv[(v + k) * 2 + 1] = su ? su[k * 2 + 1]! : 0;
          }
          for (let k = 0; k < si.length; k++) idx[i + k] = si[k]! + v;
          v += count;
          i += si.length;
        }
      }
      const mesh = new Mesh(`merged@L${level}`, scene);
      mesh.setVerticesData(VertexBuffer.PositionKind, pos);
      mesh.setVerticesData(VertexBuffer.NormalKind, nrm);
      mesh.setVerticesData(VertexBuffer.UVKind, uv);
      mesh.setIndices(idx);
      mesh.sideOrientation = lv.side;
      mesh.material = lv.material;
      mesh.isPickable = false;
      mesh.freezeWorldMatrix();
      out.push({ level, mesh, instances: lv.instances });
    }
    return out;
  }
}