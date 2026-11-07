// Roads (M3): ONE merged ribbon mesh for every road of the world (D21: one draw call), built from world.json polylines.
// The generator levels the terrain to each road's bed profile (cut/fill across the width), so a ribbon at the profile
// height lies on the ground; a small depth offset keeps it above the facets. On a bridge the river keeps its channel and
// the ribbon spans it as a deck. Cells keep their biome: a 5 m road on a 4 m grid would otherwise draw as a diamond chain.

import { Color3, Mesh, type Scene, StandardMaterial, VertexData } from '@babylonjs/core';
import type { WorldManifest } from '../api';

export class RoadRibbons {
  private mesh: Mesh | null = null;
  private readonly material: StandardMaterial;
  private readonly scene: Scene;
  widthM = 5;

  constructor(scene: Scene) {
    this.scene = scene;
    this.material = new StandardMaterial('road', scene);
    this.material.diffuseColor = new Color3(0.62, 0.53, 0.38);
    this.material.specularColor = Color3.Black();
    this.material.zOffset = -2; // drawn over the coplanar bed
    this.material.backFaceCulling = false;
  }

  setWorld(world: WorldManifest, widthM: number): void {
    this.mesh?.dispose();
    this.mesh = null;
    this.widthM = widthM;
    const built = buildRibbons([...world.roads, ...(world.lanes ?? [])], widthM / 2, world.bridges ?? []);
    if (!built) return;
    const m = new Mesh('roads', this.scene);
    const vd = new VertexData();
    vd.positions = built.positions;
    vd.indices = built.indices;
    vd.normals = built.normals;
    vd.applyToMesh(m, false);
    m.material = this.material;
    m.isPickable = false;
    m.freezeWorldMatrix();
    this.mesh = m;
  }
}

/** Pure: polylines → ribbon triangles (two vertices per point, offset along the 2D normal); a line's own `half` (town lanes) wins. Unit-tested. */
export function buildRibbons(roads: readonly { points: number[]; height: number[]; half?: number }[], halfDefault: number,
  decks: readonly { x: number; z: number; dx: number; dz: number; half_length: number; half_width: number }[] = []): { positions: Float32Array; indices: Uint32Array; normals: Float32Array } | null {
  let points = 0;
  for (const r of roads) points += r.points.length / 2;
  if (points === 0) return null;
  const positions = new Float32Array(points * 6);
  const normals = new Float32Array(points * 6);
  const indices: number[] = [];
  let v = 0;
  for (const r of roads) {
    const n = r.points.length / 2;
    const base = v;
    const half = r.half ?? halfDefault;
    let prevUnder = false;
    for (let k = 0; k < n; k++) {
      const a = Math.max(0, k - 1), b = Math.min(n - 1, k + 1);
      let dx = r.points[b * 2]! - r.points[a * 2]!, dz = r.points[b * 2 + 1]! - r.points[a * 2 + 1]!;
      const len = Math.sqrt(dx * dx + dz * dz) || 1;
      dx /= len;
      dz /= len;
      const x = r.points[k * 2]!, z = r.points[k * 2 + 1]!, y = r.height[k]! + 0.05;
      // left = (−dz, dx), right = (dz, −dx) in the XZ plane
      positions.set([x - dz * half, y, z + dx * half, x + dz * half, y, z - dx * half], v * 3);
      normals.set([0, 1, 0, 0, 1, 0], v * 3);
      v += 2;
      // Under a bridge deck the ribbon stops (mmo-main: the road ran over the deck): a quad is emitted only when neither end
      // lies under a deck, so the ribbon ends at the abutments.
      const under = decks.some((d) => {
        const ex = x - d.x, ez = z - d.z;
        return Math.abs(ex * d.dx + ez * d.dz) <= d.half_length && Math.abs(ex * d.dz - ez * d.dx) <= d.half_width + half;
      });
      if (k > 0 && !under && !prevUnder) {
        const p = base + (k - 1) * 2;
        indices.push(p, p + 1, p + 2, p + 1, p + 3, p + 2);
      }
      prevUnder = under;
    }
  }
  return { positions, indices: new Uint32Array(indices), normals };
}
