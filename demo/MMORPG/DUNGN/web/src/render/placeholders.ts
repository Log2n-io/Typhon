// Placeholder renderer (M0–M3): one merged box mesh per (asset, level), placed with thin instances.
// Boxes come from the bundle's asset table (ph.* entries carry their boxes). MeshBuilder boxes are wound correctly
// for a right-handed scene by Babylon itself (D12: no hand-built triangles here).

import { Color3, Matrix, Mesh, MeshBuilder, Quaternion, type Scene, StandardMaterial, Vector3 } from '@babylonjs/core';
import type { Manifest } from '../api';
import { type GridPiece, slotAnchor, type TilesBin } from '../bundle/codec';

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
  private meshes: { mesh: Mesh; level: number }[] = [];
  private readonly materials = new Map<string, StandardMaterial>();
  stats: RenderStats = { meshes: 0, instances: 0, triangles: 0, gpuBytes: 0 };

  constructor(scene: Scene) {
    this.scene = scene;
  }

  setBundle(m: Manifest, pieces: GridPiece[], free: TilesBin['free'] = []): void {
    this.dispose();
    // Grid pieces at their slot anchor; free pieces (dressing, wall mounts) at their stored position. Both: yaw = rot·90°.
    type Placed = { pos: [number, number, number]; rot: number };
    const byKey = new Map<string, Placed[]>();
    const push = (asset: number, level: number, p: Placed) => {
      const key = `${asset}/${level}`;
      let list = byKey.get(key);
      if (!list) byKey.set(key, (list = []));
      list.push(p);
    };
    for (const p of pieces) push(p.asset, p.level, { pos: slotAnchor(p, m.frame.cell_m, m.frame.level_m, m.frame.origin), rot: p.rot });
    const o = m.frame.origin;
    for (const f of free) {
      // The room's level, never guessed from height (a torch 2 m up would round to the level above).
      const level = m.rooms[f.room - 1]?.level ?? 0;
      push(f.asset, level, { pos: [o[0]! + f.x, o[1]! + f.y, o[2]! + f.z], rot: f.rot });
    }

    const stats: RenderStats = { meshes: 0, instances: 0, triangles: 0, gpuBytes: 0 };
    const up = Vector3.Up();
    const one = Vector3.One();
    for (const [key, list] of byKey) {
      const [assetIdx, level] = key.split('/').map(Number) as [number, number];
      const asset = m.assets[assetIdx];
      if (!asset || asset.boxes.length === 0) continue; // real assets arrive at M3 (GLB through the ASSET reader)
      const mesh = this.buildMesh(asset, `${asset.id}@L${level}`);
      const matrices = new Float32Array(list.length * 16);
      const tmp = new Matrix();
      list.forEach((p, k) => {
        // yaw = rot·90° about +Y; in the right-handed frame a quarter turn maps +Z → +X (glTF convention).
        Matrix.ComposeToRef(one, Quaternion.RotationAxis(up, (p.rot * Math.PI) / 2), new Vector3(p.pos[0], p.pos[1], p.pos[2]), tmp);
        tmp.copyToArray(matrices, k * 16);
      });
      mesh.thinInstanceSetBuffer('matrix', matrices, 16, true);
      this.meshes.push({ mesh, level });

      const tris = (mesh.getTotalIndices() / 3) * list.length;
      stats.meshes++;
      stats.instances += list.length;
      stats.triangles += tris;
      stats.gpuBytes += mesh.getTotalVertices() * 32 + mesh.getTotalIndices() * 4 + matrices.byteLength; // pos + normal + uv
    }
    this.stats = stats;
  }

  /** Level cut-away for the orbit view: hides the levels above (shallower than) the selected one. */
  setLevelCut(selected: number): void {
    for (const { mesh, level } of this.meshes) mesh.setEnabled(level >= selected);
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
